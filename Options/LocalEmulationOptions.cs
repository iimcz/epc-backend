using System.ComponentModel.DataAnnotations;

namespace emulation_station.Options;

/// <summary>
/// Options for the local emulation backend (Station:Backend = "Local"): the emulator
/// runs as a process on this machine and stream outputs are reachable at StreamHost.
/// </summary>
public sealed class LocalEmulationOptions
{
    /// <summary>Configuration section path.</summary>
    public const string SectionName = "LocalEmulation";

    /// <summary>
    /// The externally reachable address (IP or DNS name) used in stream output
    /// ConnectionInfo — never localhost, clients connect from their own network.
    /// </summary>
    [Required]
    public string StreamHost { get; set; } = string.Empty;

    /// <summary>
    /// Sunshine web UI credentials (basic auth for the REST API inside session VMs,
    /// used to forward pairing PINs via POST /api/pin).
    /// </summary>
    public string SunshineUsername { get; set; } = string.Empty;

    /// <summary>Sunshine API credentials (see <see cref="SunshineUsername"/>).</summary>
    public string SunshinePassword { get; set; } = string.Empty;
}
