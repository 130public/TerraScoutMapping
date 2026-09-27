using System.IO.Ports;
using System.Text;
using TerraScout.Models;

namespace TerraScout.Services;

/// <summary>
/// Reads NMEA 0183 from a USB "G-mouse" style receiver. These devices enumerate
/// as a virtual COM port (u-blox CDC, Prolific or Silicon Labs bridges) and
/// stream a sentence burst once per second, so the only real work is picking the
/// right port and baud rate and surviving the cable being pulled.
/// </summary>
public sealed class NmeaSerialProvider : ILocationProvider
{
    /// <summary>
    /// Ordered by how common they are on consumer receivers. 9600 covers nearly
    /// every u-blox g-mouse; 4800 is the NMEA default still used by older
    /// SiRF-based units.
    /// </summary>
    public static readonly int[] CandidateBaudRates = { 9600, 4800, 38400, 115200, 57600, 19200 };

    /// <summary>
    /// A receiver with no satellite lock still emits empty sentences every
    /// second, so silence this long means the device is gone rather than cold.
    /// </summary>
    private static readonly TimeSpan SilenceTimeout = TimeSpan.FromSeconds(12);

    private readonly string _portName;
    private readonly int _baudRate;
    private readonly NmeaParser _parser = new();

    public string Description => $"{_portName} @ {_baudRate} baud";

    public event Action<GpsFix>? FixReceived;
    public event Action<string>? StatusChanged;

    public NmeaSerialProvider(string portName, int baudRate)
    {
        _portName = portName;
        _baudRate = baudRate;
    }

    public static string[] AvailablePorts()
    {
        try
        {
            return SerialPort.GetPortNames()
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                // COM10 must not sort before COM9.
                .OrderBy(p => int.TryParse(p.AsSpan(3), out var n) ? n : int.MaxValue)
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Probes every serial port at every candidate baud rate and returns the
    /// first that produces checksum-valid NMEA. Sentences are accepted even
    /// without a satellite lock, so a receiver that is still cold indoors is
    /// still detected.
    /// </summary>
    public static async Task<(string Port, int Baud)?> DetectAsync(
        IProgress<string>? progress, CancellationToken ct)
    {
        var ports = AvailablePorts();
        if (ports.Length == 0)
        {
            progress?.Report("No serial ports found. Plug in the GPS receiver.");
            return null;
        }

        foreach (var port in ports)
        {
            foreach (var baud in CandidateBaudRates)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"Probing {port} at {baud} baud…");

                if (await Task.Run(() => Probe(port, baud, ct), ct))
                {
                    progress?.Report($"Found NMEA receiver on {port} at {baud} baud.");
                    return (port, baud);
                }
            }
        }

        progress?.Report(
            $"No NMEA receiver found on {string.Join(", ", ports)}. " +
            "Check the driver and that no other app holds the port.");
        return null;
    }

    private static bool Probe(string portName, int baudRate, CancellationToken ct)
    {
        try
        {
            using var port = Open(portName, baudRate);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2.5);
            var buffer = new byte[1024];
            var line = new StringBuilder();

            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                int read;
                try { read = port.Read(buffer, 0, buffer.Length); }
                catch (TimeoutException) { continue; }

                foreach (var sentence in ExtractLines(buffer, read, line))
                    if (NmeaParser.IsValidSentence(sentence))
                        return true;
            }
        }
        catch (Exception)
        {
            // Port busy, access denied, or not a real device. Try the next one.
        }

        return false;
    }

    public Task RunAsync(CancellationToken ct) =>
        Task.Run(() => ReadLoop(ct), CancellationToken.None);

    private void ReadLoop(CancellationToken ct)
    {
        using var port = Open(_portName, _baudRate);
        StatusChanged?.Invoke($"Connected to {Description}. Waiting for satellites…");

        var buffer = new byte[2048];
        var line = new StringBuilder();
        var lastData = DateTime.UtcNow;
        var announcedFix = false;

        // Disposing the port from the cancellation callback is what unblocks a
        // read that is parked waiting on a device that stopped responding.
        using var registration = ct.Register(() =>
        {
            try { port.Dispose(); } catch { /* already closing */ }
        });

        while (!ct.IsCancellationRequested)
        {
            int read;
            try
            {
                read = port.Read(buffer, 0, buffer.Length);
            }
            catch (TimeoutException)
            {
                if (DateTime.UtcNow - lastData > SilenceTimeout)
                    throw new IOException($"{_portName} stopped sending data.");
                continue;
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }

            if (read <= 0) continue;
            lastData = DateTime.UtcNow;

            foreach (var sentence in ExtractLines(buffer, read, line))
            {
                if (_parser.Parse(sentence) is not { } fix) continue;

                if (!announcedFix)
                {
                    announcedFix = true;
                    StatusChanged?.Invoke($"Fix acquired on {Description}.");
                }

                FixReceived?.Invoke(fix);
            }
        }
    }

    private static SerialPort Open(string portName, int baudRate)
    {
        var port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            ReadTimeout = 1000,
            WriteTimeout = 1000,
            // Several USB receivers keep their transmitter powered down until the
            // host asserts these lines, and then never send a single sentence.
            DtrEnable = true,
            RtsEnable = true,
        };

        port.Open();
        port.DiscardInBuffer();
        return port;
    }

    /// <summary>
    /// Splits a raw read into complete lines, carrying any partial tail in
    /// <paramref name="pending"/>. Sentences are plain ASCII and can be split
    /// across reads at any byte.
    /// </summary>
    private static List<string> ExtractLines(byte[] buffer, int count, StringBuilder pending)
    {
        var lines = new List<string>();

        for (var i = 0; i < count; i++)
        {
            var c = (char)buffer[i];

            if (c is '\r' or '\n')
            {
                if (pending.Length > 0)
                {
                    lines.Add(pending.ToString());
                    pending.Clear();
                }
                continue;
            }

            // A missing terminator on a noisy line must not grow without bound.
            if (pending.Length > 256) pending.Clear();
            pending.Append(c);
        }

        return lines;
    }
}
