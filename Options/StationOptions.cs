using System.ComponentModel.DataAnnotations;

namespace emulation_station.Options;

/// <summary>Station-wide settings (bound to "Station").</summary>
public sealed class StationOptions
{
    /// <summary>Configuration section path.</summary>
    public const string SectionName = "Station";

    /// <summary>
    /// Root directory for all persistent state (packages, metadata, saves). Everything the
    /// station needs lives under this folder so the installation is fully self-contained.
    /// Resolved to an absolute path at startup; relative paths are anchored at the content root.
    /// </summary>
    [Required]
    public string DataDirectory { get; set; } = "data";

    /// <summary>
    /// Machine-assigned device ID used when registering with tms-backend. Normalized
    /// (trimmed, lower-invariant) at startup. If empty, a stable ID is derived from the
    /// machine name and persisted.
    /// </summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>
    /// Selects the station backend pair (package store + emulation backend):
    /// "Local" (default) or "Ovirt" (future). Registered by AddStationBackend.
    /// </summary>
    public string Backend { get; set; } = "Local";

    /// <summary>
    /// How long a stream session may go without a client ping before the station stops
    /// it — prevents orphaned VMs/processes when a browser tab is closed or the network
    /// drops. 0 disables expiry. Default 300 (5 minutes).
    /// </summary>
    [Range(0, int.MaxValue)]
    public int SessionIdleTimeoutSeconds { get; set; } = 300;
}
