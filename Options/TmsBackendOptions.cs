using System.ComponentModel.DataAnnotations;

namespace emulation_station.Options;

/// <summary>tms-backend connection settings (bound to "TmsBackend").</summary>
public sealed class TmsBackendOptions
{
    /// <summary>Configuration section path.</summary>
    public const string SectionName = "TmsBackend";

    /// <summary>Base URL of the tms-backend instance to register with and receive commands from.</summary>
    [Required]
    [Url]
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Shared secret for PC registration (X-Registration-Secret header). The same value
    /// configured on the tms-backend side under PcRegistration:Secret.
    /// </summary>
    [Required]
    [MinLength(32)]
    public string RegistrationSecret { get; set; } = string.Empty;

    /// <summary>
    /// Whether to attempt registration with tms-backend on startup and retry until successful.
    /// Set to false when running fully offline / standalone.
    /// </summary>
    public bool AutoRegister { get; set; } = true;

    /// <summary>Seconds between registration retry attempts when the backend is unreachable.</summary>
    [Range(5, 3600)]
    public int RegisterRetrySeconds { get; set; } = 30;
}
