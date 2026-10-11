using System.ComponentModel.DataAnnotations;

namespace emulation_station.Options;

public sealed class StationOptions
{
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
}
