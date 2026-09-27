using TerraScout.Models;

namespace TerraScout.Services;

/// <summary>
/// A source of position reports. Implementations run until cancelled or until
/// the underlying hardware fails; <see cref="GpsService"/> owns the retry loop
/// so reconnect behaviour is identical for every source.
/// </summary>
public interface ILocationProvider
{
    /// <summary>Human-readable name of the concrete source, e.g. "COM5 @ 9600".</summary>
    string Description { get; }

    event Action<GpsFix>? FixReceived;

    /// <summary>Progress and diagnostic text for the UI.</summary>
    event Action<string>? StatusChanged;

    /// <summary>
    /// Runs until <paramref name="ct"/> is cancelled. Throws when the source
    /// fails in a way that a reconnect could fix (cable pulled, port vanished).
    /// </summary>
    Task RunAsync(CancellationToken ct);
}
