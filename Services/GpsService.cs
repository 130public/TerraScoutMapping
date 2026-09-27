using Microsoft.UI.Dispatching;
using TerraScout.Models;

namespace TerraScout.Services;

public enum GpsSourceKind
{
    /// <summary>Probe for a USB NMEA receiver, then fall back to Windows location.</summary>
    AutoDetect,
    Windows,
    Serial,
}

/// <summary>
/// Owns the active location provider, its reconnect policy, and marshalling of
/// fixes onto the UI thread. Keeping the retry loop here means a USB receiver
/// that is unplugged and replugged mid-trip recovers on its own, and the map
/// never has to care which source is live.
/// </summary>
public sealed class GpsService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly DispatcherQueue _dispatcher;
    private CancellationTokenSource? _cts;
    private Task? _worker;

    public GpsService(DispatcherQueue dispatcher) => _dispatcher = dispatcher;

    /// <summary>Raised on the UI thread for every accepted position report.</summary>
    public event Action<GpsFix>? FixReceived;

    /// <summary>Raised on the UI thread with status text for the side pane.</summary>
    public event Action<string>? StatusChanged;

    /// <summary>Raised on the UI thread when the service stops itself after a fatal error.</summary>
    public event Action? Stopped;

    public bool IsRunning => _cts is { IsCancellationRequested: false };
    public GpsFix? LastFix { get; private set; }

    public void Start(GpsSourceKind kind, string? portName = null, int? baudRate = null)
    {
        if (IsRunning) return;

        LastFix = null;
        _cts = new CancellationTokenSource();
        _worker = RunAsync(kind, portName, baudRate, _cts.Token);
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        var worker = _worker;
        _cts = null;
        _worker = null;

        if (cts is null) return;

        await cts.CancelAsync();

        if (worker is not null)
        {
            try { await worker; }
            catch (OperationCanceledException) { /* expected */ }
            catch (Exception) { /* already reported */ }
        }

        cts.Dispose();
        Report("GPS stopped.");
    }

    private async Task RunAsync(
        GpsSourceKind kind, string? portName, int? baudRate, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            ILocationProvider? provider = null;

            try
            {
                provider = await ResolveProviderAsync(kind, portName, baudRate, ct);

                if (provider is null)
                {
                    // Nothing to connect to yet — most often the receiver has not
                    // finished enumerating. Wait and probe again.
                    await Task.Delay(RetryDelay, ct);
                    continue;
                }

                provider.FixReceived += OnFixReceived;
                provider.StatusChanged += Report;

                await provider.RunAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (InvalidOperationException ex)
            {
                // Configuration problems (denied permission, no hardware) will not
                // fix themselves by retrying, so the service stops and says why.
                Report(ex.Message);
                _dispatcher.TryEnqueue(() => Stopped?.Invoke());
                return;
            }
            catch (Exception ex)
            {
                Report($"{ex.Message} Reconnecting in {RetryDelay.TotalSeconds:0}s…");
            }
            finally
            {
                if (provider is not null)
                {
                    provider.FixReceived -= OnFixReceived;
                    provider.StatusChanged -= Report;
                }
            }

            if (ct.IsCancellationRequested) return;

            try { await Task.Delay(RetryDelay, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task<ILocationProvider?> ResolveProviderAsync(
        GpsSourceKind kind, string? portName, int? baudRate, CancellationToken ct)
    {
        switch (kind)
        {
            case GpsSourceKind.Windows:
                return new WindowsLocationProvider();

            case GpsSourceKind.Serial when !string.IsNullOrWhiteSpace(portName):
                // An explicitly chosen port still gets its baud rate probed when
                // the user did not pin one, which is the common case.
                if (baudRate is { } baud) return new NmeaSerialProvider(portName, baud);

                Report($"Detecting baud rate on {portName}…");
                var detected = await DetectPortAsync(portName, ct);
                if (detected is null)
                {
                    Report($"No NMEA data on {portName}. Check the receiver and its driver.");
                    return null;
                }
                return new NmeaSerialProvider(portName, detected.Value);

            case GpsSourceKind.Serial:
                Report("No serial port selected.");
                return null;

            default:
                Report("Looking for a USB GPS receiver…");
                var found = await NmeaSerialProvider.DetectAsync(new Progress<string>(Report), ct);

                if (found is { } hit) return new NmeaSerialProvider(hit.Port, hit.Baud);

                Report("No USB receiver found — falling back to Windows location.");
                return new WindowsLocationProvider();
        }
    }

    private static async Task<int?> DetectPortAsync(string portName, CancellationToken ct)
    {
        foreach (var baud in NmeaSerialProvider.CandidateBaudRates)
        {
            ct.ThrowIfCancellationRequested();

            var probe = new NmeaSerialProvider(portName, baud);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(3));

            var received = new TaskCompletionSource<bool>();
            void OnFix(GpsFix _) => received.TrySetResult(true);
            probe.FixReceived += OnFix;

            try
            {
                var run = probe.RunAsync(attempt.Token);
                var completed = await Task.WhenAny(run, received.Task);
                await attempt.CancelAsync();

                if (completed == received.Task) return baud;
            }
            catch (Exception)
            {
                // Port busy or wrong rate; fall through to the next candidate.
            }
            finally
            {
                probe.FixReceived -= OnFix;
            }
        }

        // No position yet is not the same as no device: fall back to a raw
        // sentence probe so a cold receiver indoors still connects.
        var raw = await NmeaSerialProvider.DetectAsync(null, ct);
        return raw?.Port.Equals(portName, StringComparison.OrdinalIgnoreCase) == true
            ? raw.Value.Baud
            : null;
    }

    private void OnFixReceived(GpsFix fix)
    {
        if (!double.IsFinite(fix.Lat) || !double.IsFinite(fix.Lon)) return;
        if (fix.Lat is < -90 or > 90 || fix.Lon is < -180 or > 180) return;

        // A receiver with no lock emits an exact 0,0 "null island" position.
        if (Math.Abs(fix.Lat) < 1e-9 && Math.Abs(fix.Lon) < 1e-9) return;

        _dispatcher.TryEnqueue(() =>
        {
            LastFix = fix;
            FixReceived?.Invoke(fix);
        });
    }

    private void Report(string message) =>
        _dispatcher.TryEnqueue(() => StatusChanged?.Invoke(message));
}
