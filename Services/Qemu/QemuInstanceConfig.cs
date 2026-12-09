using System.Globalization;
using System.Text;
using emulation_station.Options;

namespace emulation_station.Services.Qemu;

/// <summary>
/// Per-instance QEMU configuration, built fluently and rendered to a command line by
/// <see cref="BuildArguments"/>. This is the building block for the local backend: session
/// launch composes resources, drives, networking and passthrough here, and station
/// operators can inject site-specific flags via <see cref="WithExtraArgsFile"/>.
/// </summary>
public sealed class QemuInstanceConfig
{
    private readonly List<DriveSpec> _drives = [];
    private readonly List<string[]> _networks = [];
    private readonly List<string> _pciArgs = [];
    private readonly List<string> _extraArgs = [];
    private readonly List<(string Model, string AudiodevId)> _audioDevices = [];
    private int _networkCount;
    private int _rootPortCount;
    private string? _qmpSocketPath;
    private string? _vncArg;
    private string? _audioBackendId;
    private string? _audioBackendDriver;

    /// <summary>QEMU binary to run (resolved via PATH when a bare name).</summary>
    public string BinaryPath { get; private set; } = "qemu-system-x86_64";
    /// <summary>Machine type (-machine).</summary>
    public string? MachineType { get; private set; } = "q35";
    /// <summary>Accelerator (-accel), e.g. "kvm" or "tcg".</summary>
    public string? Accelerator { get; private set; } = "kvm";
    /// <summary>CPU model (-cpu), e.g. "host".</summary>
    public string? CpuModel { get; private set; } = "host";
    /// <summary>Guest RAM in MiB (-m).</summary>
    public int MemoryMb { get; private set; } = 4096;
    /// <summary>Guest vCPU count (-smp).</summary>
    public int CpuCores { get; private set; } = 4;
    /// <summary>Display backend (-display), e.g. "none".</summary>
    public string? Display { get; private set; } = "none";
    /// <summary>Boot order (-boot order=…), e.g. "c".</summary>
    public string? BootOrder { get; private set; } = "c";
    /// <summary>Instance name (-name).</summary>
    public string? Name { get; private set; }
    /// <summary>Emulated graphics device (-device …).</summary>
    public string? GraphicsDevice { get; private set; }

    private sealed record DriveSpec(string Id, string Path, string Format, bool ReadOnly, bool Removable);

    /// <summary>Creates a config pre-filled from the station's <see cref="QemuOptions"/>.</summary>
    public static QemuInstanceConfig FromOptions(QemuOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new QemuInstanceConfig()
            .WithBinaryPath(options.BinaryPath)
            .WithMachineType(options.MachineType)
            .WithAccelerator(string.IsNullOrWhiteSpace(options.Accelerator) ? null : options.Accelerator)
            .WithCpuModel(string.IsNullOrWhiteSpace(options.CpuModel) ? null : options.CpuModel)
            .WithMemory(options.MemoryMb)
            .WithCpuCores(options.CpuCores)
            .WithDisplay(string.IsNullOrWhiteSpace(options.Display) ? null : options.Display)
            .WithGraphicsDevice(string.IsNullOrWhiteSpace(options.GraphicsDevice) ? null : options.GraphicsDevice)
            .WithBootOrder(string.IsNullOrWhiteSpace(options.BootOrder) ? null : options.BootOrder);
    }

    // ── Machine / resources ──────────────────────────────────────────────

    /// <summary>Sets the QEMU binary to run.</summary>
    public QemuInstanceConfig WithBinaryPath(string binaryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(binaryPath);
        BinaryPath = binaryPath;
        return this;
    }

    /// <summary>Null/empty omits the -machine flag (QEMU default).</summary>
    public QemuInstanceConfig WithMachineType(string? machineType)
    {
        MachineType = machineType;
        return this;
    }

    /// <summary>Null/empty omits the -accel flag (QEMU default, usually TCG).</summary>
    public QemuInstanceConfig WithAccelerator(string? accelerator)
    {
        Accelerator = accelerator;
        return this;
    }

    /// <summary>Null/empty omits the -cpu flag (QEMU default).</summary>
    public QemuInstanceConfig WithCpuModel(string? cpuModel)
    {
        CpuModel = cpuModel;
        return this;
    }

    /// <summary>Guest RAM in MiB (-m).</summary>
    public QemuInstanceConfig WithMemory(int megabytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(megabytes, 1);
        MemoryMb = megabytes;
        return this;
    }

    /// <summary>Guest vCPU count (-smp).</summary>
    public QemuInstanceConfig WithCpuCores(int cores)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cores, 1);
        CpuCores = cores;
        return this;
    }

    /// <summary>Emulated graphics device (-device), e.g. "VGA", "virtio-vga", "qxl-vga". Null/empty omits the flag (QEMU default).</summary>
    public QemuInstanceConfig WithGraphicsDevice(string? device)
    {
        GraphicsDevice = device;
        return this;
    }

    /// <summary>Instance name (-name), shows up in process listings.</summary>
    public QemuInstanceConfig WithName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        return this;
    }

    /// <summary>Display backend (-display), e.g. "none", "gtk", "vnc=:0". Null/empty omits the flag.</summary>
    public QemuInstanceConfig WithDisplay(string? display)
    {
        Display = display;
        return this;
    }

    /// <summary>Boot order (-boot order=…), e.g. "c" (first disk), "d" (cdrom). Null/empty omits the flag.</summary>
    public QemuInstanceConfig WithBootOrder(string? bootOrder)
    {
        BootOrder = bootOrder;
        return this;
    }

    // ── Storage ──────────────────────────────────────────────────────────

    /// <summary>
    /// Attaches a disk image as a drive with the given id (e.g. "game", "kiosk") — the id
    /// is how the guest (and later code) refers to the drive. Default format is qcow2,
    /// default interface is virtio-blk.
    /// </summary>
    public QemuInstanceConfig WithDrive(
        string id,
        string path,
        string format = "qcow2",
        bool readOnly = false,
        bool removable = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _drives.Add(new DriveSpec(id, path, format, readOnly, removable));
        return this;
    }

    // ── Networking ───────────────────────────────────────────────────────

    /// <summary>
    /// User-mode (slirp) networking: the guest gets NAT'd outbound access, and each
    /// host→guest port forward is published on the host (e.g. RDP/Sunshine). The map is
    /// host port → guest port. May be called multiple times for multiple NICs.
    /// </summary>
    public QemuInstanceConfig WithUserNetwork(IReadOnlyDictionary<int, int>? hostForwards = null)
    {
        var id = $"net{_networkCount++}";
        var netdev = new StringBuilder($"user,id={id}");
        if (hostForwards is { Count: > 0 })
        {
            foreach (var (hostPort, guestPort) in hostForwards.OrderBy(kv => kv.Key))
            {
                netdev.Append(CultureInfo.InvariantCulture, $",hostfwd=tcp::{hostPort}-:{guestPort}");
            }
        }

        _networks.Add(["-netdev", netdev.ToString(), "-device", $"virtio-net-pci,netdev={id}"]);
        return this;
    }

    /// <summary>
    /// Bridged networking: attaches the guest to a host bridge (real presence on the LAN).
    /// May be called multiple times for multiple NICs.
    /// </summary>
    public QemuInstanceConfig WithBridgedNetwork(string bridgeInterface)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bridgeInterface);
        var id = $"net{_networkCount++}";
        _networks.Add(["-netdev", $"bridge,id={id},br={bridgeInterface}", "-device", $"virtio-net-pci,netdev={id}"]);
        return this;
    }

    // ── Passthrough / control ────────────────────────────────────────────

    /// <summary>
    /// Passes a host PCI device (BDF address like "0000:01:00.0", e.g. a GPU) through to
    /// the guest via vfio-pci. On q35 machines the device is placed behind its own
    /// pcie-root-port, which is where vfio devices belong on that chipset.
    /// </summary>
    public QemuInstanceConfig WithPciPassthrough(string pciAddress)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pciAddress);
        if (MachineType?.StartsWith("q35", StringComparison.OrdinalIgnoreCase) == true)
        {
            var rootPortId = $"rp{_rootPortCount++}";
            _pciArgs.Add("-device");
            _pciArgs.Add($"pcie-root-port,id={rootPortId},bus=pcie.0");
            _pciArgs.Add("-device");
            _pciArgs.Add($"vfio-pci,host={pciAddress},bus={rootPortId}");
        }
        else
        {
            _pciArgs.Add("-device");
            _pciArgs.Add($"vfio-pci,host={pciAddress}");
        }

        return this;
    }

    /// <summary>QMP control socket (unix), for later in-band control (reset, quit, …).</summary>
    public QemuInstanceConfig WithQmpSocket(string socketPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);
        _qmpSocketPath = socketPath;
        return this;
    }

    /// <summary>
    /// VNC server with an independent WebSocket listener. The raw VNC TCP binds to a
    /// loopback address (unreachable from the network — the whole 127/8 block is loopback
    /// on Linux); browsers connect via the WebSocket listener for view-only console access.
    /// Requires QEMU 6.0+ (websocket=host:port syntax). Display is always 0; each session
    /// must use a distinct loopback host so the fixed TCP port 5900 never collides.
    /// When <paramref name="audiodevId"/> is set, the VNC server captures audio from that
    /// audiodev (audiodev=… on the -vnc option), so VNC clients that advertise QEMU's audio
    /// pseudo-encoding (-259) receive the guest's sound on the same connection as the
    /// framebuffer — audio rides the VNC channel, no extra listener.
    /// </summary>
    public QemuInstanceConfig WithVncWebSocketLoopback(string loopbackHost, string wsHost, int wsPort, string? audiodevId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(loopbackHost);
        ArgumentException.ThrowIfNullOrWhiteSpace(wsHost);
        ArgumentOutOfRangeException.ThrowIfLessThan(wsPort, 1);
        _vncArg = $"{loopbackHost}:0,websocket={wsHost}:{wsPort}";
        if (!string.IsNullOrWhiteSpace(audiodevId))
        {
            _vncArg += $",audiodev={audiodevId}";
        }
        return this;
    }

    // ── Audio ────────────────────────────────────────────────────────────

    /// <summary>
    /// Audio backend (-audiodev driver,id=…). The driver spec may include extra
    /// comma-separated audiodev options (e.g. "pa,server=…"); the id is appended here.
    /// The guest's playback is captured from this audiodev and streamed to VNC clients
    /// (see <see cref="WithVncWebSocketLoopback"/>).
    /// </summary>
    public QemuInstanceConfig WithAudioBackend(string id, string driverSpec)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(driverSpec);
        _audioBackendId = id;
        _audioBackendDriver = driverSpec;
        return this;
    }

    /// <summary>
    /// Attaches an emulated sound card to the given audiodev (-device model,audiodev=…).
    /// "intel-hda" is paired with an hda-duplex codec — the controller alone has no codec
    /// and produces no audio streams. May be called multiple times.
    /// </summary>
    public QemuInstanceConfig WithAudioDevice(string model, string audiodevId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(audiodevId);
        _audioDevices.Add((model, audiodevId));
        if (model.Equals("intel-hda", StringComparison.OrdinalIgnoreCase))
        {
            _audioDevices.Add(("hda-duplex", audiodevId));
        }
        return this;
    }

    // ── Extra arguments ──────────────────────────────────────────────────

    /// <summary>Appends raw QEMU arguments verbatim (later arguments override earlier ones).</summary>
    public QemuInstanceConfig WithExtraArgs(IEnumerable<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        _extraArgs.AddRange(args.Where(a => !string.IsNullOrWhiteSpace(a)));
        return this;
    }

    /// <summary>
    /// Reads additional QEMU arguments from a file: one or more whitespace-separated
    /// arguments per line; blank lines and '#' comments are ignored. Relative paths
    /// resolve against the station's working directory.
    /// </summary>
    public QemuInstanceConfig WithExtraArgsFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"QEMU extra arguments file not found: '{fullPath}'.", fullPath);
        }

        var args = new List<string>();
        foreach (var rawLine in File.ReadLines(fullPath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            args.AddRange(line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }

        return WithExtraArgs(args);
    }

    // ── Rendering ────────────────────────────────────────────────────────

    /// <summary>Renders the full QEMU command-line arguments (without the binary path).</summary>
    public IReadOnlyList<string> BuildArguments()
    {
        var args = new List<string>();

        if (!string.IsNullOrWhiteSpace(Accelerator))
        {
            args.Add("-accel");
            args.Add(Accelerator);
        }

        if (!string.IsNullOrWhiteSpace(MachineType))
        {
            args.Add("-machine");
            args.Add(MachineType);
        }

        if (!string.IsNullOrWhiteSpace(CpuModel))
        {
            args.Add("-cpu");
            args.Add(CpuModel);
        }

        args.Add("-smp");
        args.Add(CpuCores.ToString(CultureInfo.InvariantCulture));
        args.Add("-m");
        args.Add(MemoryMb.ToString(CultureInfo.InvariantCulture));

        if (!string.IsNullOrWhiteSpace(Name))
        {
            args.Add("-name");
            args.Add(Name);
        }

        if (!string.IsNullOrWhiteSpace(Display))
        {
            args.Add("-display");
            args.Add(Display);
        }

        if (!string.IsNullOrWhiteSpace(GraphicsDevice))
        {
            args.Add("-device");
            args.Add(GraphicsDevice);
        }

        if (!string.IsNullOrWhiteSpace(BootOrder))
        {
            args.Add("-boot");
            args.Add($"order={BootOrder}");
        }

        if (_drives.Count > 0)
        {
            // We have drives, so first add an initial virtio-scsi device to attach them to.
            args.Add("-device");
            args.Add("virtio-scsi-pci,id=scsi0");
        }
        foreach (var drive in _drives)
        {
            var devSpec = $"scsi-hd,drive={drive.Id},bus=scsi0.0";

            // QEMU's -drive syntax is comma-separated; a literal comma in the path is escaped as ",,".
            var driveSpec = $"id={drive.Id},file={drive.Path.Replace(",", ",,")},format={drive.Format},if=none,media=disk";
            if (drive.ReadOnly)
            {
                driveSpec += ",readonly=on";
            }
            if (drive.Removable)
            {
                devSpec += ",removable=on";
            }

            args.Add("-drive");
            args.Add(driveSpec);
            args.Add("-device");
            args.Add(devSpec);
        }

        foreach (var network in _networks)
        {
            args.AddRange(network);
        }

        args.AddRange(_pciArgs);

        if (!string.IsNullOrWhiteSpace(_audioBackendDriver))
        {
            args.Add("-audiodev");
            args.Add($"{_audioBackendDriver},id={_audioBackendId}");
        }
        foreach (var (model, audiodevId) in _audioDevices)
        {
            args.Add("-device");
            if (model.Equals("intel-hda", StringComparison.OrdinalIgnoreCase))
                args.Add(model);
            else
                args.Add($"{model},audiodev={audiodevId}");
        }

        if (!string.IsNullOrWhiteSpace(_qmpSocketPath))
        {
            args.Add("-qmp");
            args.Add($"unix:{_qmpSocketPath},server=on,wait=off");
        }

        if (!string.IsNullOrWhiteSpace(_vncArg))
        {
            args.Add("-vnc");
            args.Add(_vncArg);
        }

        // Extra arguments go last so they can override anything above.
        args.AddRange(_extraArgs);

        return args;
    }
}
