using System.ComponentModel.DataAnnotations;

namespace emulation_station.Options;

/// <summary>
/// QEMU configuration for the local emulation backend (bound to "LocalEmulation:Qemu").
/// These are the station-wide defaults for every session's VM; per-session composition
/// (drives, networking, passthrough, extra flags) happens in QemuInstanceConfig.
/// </summary>
public sealed class QemuOptions : IValidatableObject
{
    /// <summary>Configuration section path (nested under LocalEmulation).</summary>
    public const string SectionName = "LocalEmulation:Qemu";

    /// <summary>QEMU binary, resolved via PATH when it's a bare name. Default: qemu-system-x86_64.</summary>
    [Required]
    public string BinaryPath { get; set; } = "qemu-system-x86_64";

    /// <summary>
    /// qemu-img binary (used to create per-session disk overlays), resolved via PATH
    /// when it's a bare name. Default: qemu-img.
    /// </summary>
    [Required]
    public string QemuImgPath { get; set; } = "qemu-img";

    /// <summary>QEMU machine type. Default: q35.</summary>
    [Required]
    public string MachineType { get; set; } = "q35";

    /// <summary>Accelerator: "kvm" (default) or "tcg". Empty omits the flag (QEMU default).</summary>
    public string Accelerator { get; set; } = "kvm";

    /// <summary>CPU model. "host" (default) passes the host CPU through — requires KVM.</summary>
    [Required]
    public string CpuModel { get; set; } = "host";

    /// <summary>Guest RAM in MiB.</summary>
    [Range(128, 1_048_576)]
    public int MemoryMb { get; set; } = 4096;

    /// <summary>Guest vCPU count.</summary>
    [Range(1, 256)]
    public int CpuCores { get; set; } = 4;

    /// <summary>
    /// Display backend. "none" (default) runs headless — no video reaches a client yet;
    /// set e.g. "vnc=:0" while bringing up an image.
    /// </summary>
    public string Display { get; set; } = "none";

    /// <summary>Boot order (QEMU -boot order=…). Default "c" (first hard disk). Empty omits the flag.</summary>
    public string BootOrder { get; set; } = "c";

    /// <summary>Kiosk to mount as the kiosk drive. Empty (default) picks the first ready kiosk.</summary>
    public string KioskId { get; set; } = string.Empty;

    /// <summary>Disk image file name inside a game package's content directory.</summary>
    [Required]
    public string GameDiskFileName { get; set; } = "game.qcow2";

    /// <summary>Disk image file name inside a kiosk's content directory.</summary>
    [Required]
    public string KioskDiskFileName { get; set; } = "kiosk.qcow2";

    /// <summary>
    /// Optional file with extra QEMU arguments (whitespace-separated, '#' comments, one or
    /// more per line). Applied to every session; extra arguments come last on the command
    /// line, so they can override the generated ones. Relative paths resolve against the
    /// station's working directory.
    /// </summary>
    public string ExtraArgsFile { get; set; } = string.Empty;

    /// <summary>
    /// Host PCI devices (BDF addresses, e.g. "0000:01:00.0") passed through to every session
    /// via vfio-pci — e.g. the GPU for Sunshine streaming. Empty by default.
    /// </summary>
    public IReadOnlyList<string> PciPassthroughDevices { get; set; } = [];

    /// <summary>
    /// Enable a per-session VNC WebSocket listener for view-only console access in the
    /// browser (via noVNC). The raw VNC TCP listener binds to a per-session loopback
    /// address (never reachable from the network); only the WebSocket port is exposed.
    /// Requires QEMU 6.0+ (websocket=host:port syntax). Default: true.
    /// </summary>
    public bool EnableVncView { get; set; } = true;

    /// <summary>
    /// First port of the host port pool. Every session allocates its own host-forwarded
    /// ports (RDP, Sunshine, Sunshine API, …) from this range, so concurrent sessions
    /// never collide. Default 41000.
    /// </summary>
    [Range(1024, 65535)]
    public int PortRangeStart { get; set; } = 41000;

    /// <summary>Last port of the host port pool (inclusive). Default 41099.</summary>
    [Range(1024, 65535)]
    public int PortRangeEnd { get; set; } = 41099;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (PortRangeStart > PortRangeEnd)
        {
            yield return new ValidationResult(
                $"{nameof(PortRangeStart)} ({PortRangeStart}) must be less than or equal to {nameof(PortRangeEnd)} ({PortRangeEnd}).",
                [nameof(PortRangeStart), nameof(PortRangeEnd)]);
        }
    }
}
