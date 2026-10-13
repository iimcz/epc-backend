using System.ComponentModel.DataAnnotations;

namespace emulation_station.Options;

/// <summary>
/// Options for the local emulation backend (Station:Backend = "Local"): the emulator
/// runs as a process on this machine and stream outputs are reachable at StreamHost.
/// </summary>
public sealed class LocalEmulationOptions
{
    public const string SectionName = "LocalEmulation";

    /// <summary>
    /// The externally reachable address (IP or DNS name) used in stream output
    /// ConnectionInfo — never localhost, clients connect from their own network.
    /// </summary>
    [Required]
    public string StreamHost { get; set; } = string.Empty;

    /// <summary>Host port forwarded to the instance's RDP server.</summary>
    [Range(1, 65535)]
    public int RdpHostPort { get; set; } = 3389;

    /// <summary>Host port forwarded to the instance's Sunshine (Moonlight) server.</summary>
    [Range(1, 65535)]
    public int SunshineHostPort { get; set; } = 47989;

    /// <summary>Host port forwarded to the instance's Sunshine API (used for PIN pairing).</summary>
    [Range(1, 65535)]
    public int SunshineApiPort { get; set; } = 47984;

    /// <summary>Sunshine API credentials (for forwarding pairing PINs). Used from Phase 3.</summary>
    public string SunshineUsername { get; set; } = string.Empty;

    /// <summary>Sunshine API credentials (for forwarding pairing PINs). Used from Phase 3.</summary>
    public string SunshinePassword { get; set; } = string.Empty;
}
