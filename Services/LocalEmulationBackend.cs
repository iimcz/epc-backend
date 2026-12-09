using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using emulation_station.Options;
using emulation_station.Services.Qemu;
using emulation_station.Storage;

namespace emulation_station.Services;

/// <summary>
/// Local emulation backend: runs each session as a QEMU process on this machine
/// (Linux-only; <see cref="IsSupported"/> gates on the OS). A session mounts the game
/// package's qcow2 disk (drive id "game") and a kiosk's qcow2 disk (drive id "kiosk")
/// through per-session overlays — the shared base images stay read-only, so any number of
/// concurrent sessions can run, even of the same game. Each session also gets its own
/// host-forwarded ports (RDP/Sunshine/Sunshine API) allocated from the host port pool.
/// Sessions are tracked in memory, keyed by session id.
/// </summary>
public sealed class LocalEmulationBackend(
    IOptions<LocalEmulationOptions> options,
    IOptions<QemuOptions> qemuOptions,
    IOptions<StationOptions> stationOptions,
    IPackageStore packageStore,
    QemuLauncher qemuLauncher,
    QemuImageService imageService,
    HostPortPool portPool,
    IHttpClientFactory httpClientFactory,
    ILogger<LocalEmulationBackend> logger) : IEmulationBackend, IDisposable
{
    /// <summary>Drive id under which the game disk is attached.</summary>
    public const string GameDriveId = "game";

    /// <summary>Drive id under which the kiosk disk is attached.</summary>
    public const string KioskDriveId = "kiosk";

    /// <summary>
    /// Audiodev id the session's sound card is attached to; also referenced by the -vnc
    /// audiodev= option so guest audio is captured and streamed over the VNC connection.
    /// </summary>
    private const string AudioDeviceId = "audio0";

    /// <summary>Name of the configured <see cref="IHttpClientFactory"/> client used to reach the Sunshine API.</summary>
    public const string SunshineHttpClientName = "sunshine";

    // Well-known guest ports — the images run RDP/Sunshine on these; the host side of each
    // forward is per-session, allocated from the host port pool.
    private const int GuestRdpPort = 3389;
    private const int GuestSunshinePort = 47989;
    // The Sunshine REST API (POST /api/pin, GET /api/pin, …) is served by Sunshine's web
    // server (confighttp) on base port + 1 — HTTPS only, with a self-signed cert. The base
    // port's -5 offset (47984) is the nvhttp Moonlight-protocol port and has no /api routes.
    private const int GuestSunshineApiPort = 47990;

    /// <summary>Index into the per-session port allocation for each forward (one pool serves all).</summary>
    private const int RdpPortIndex = 0;
    private const int SunshinePortIndex = 1;
    private const int SunshineApiPortIndex = 2;
    private const int VncWsPortIndex = 3;
    private const int PortsPerSession = 3;
    private const int PortsPerSessionWithVnc = 4;

    /// <summary>
    /// Stream outputs the station exposes to browsers via its WebSocket proxy
    /// (GET /api/stream/{sessionId}/ws/{outputId}, bridged to the raw TCP port on loopback),
    /// mapped to their host-port pool index — the one place to edit when adding another
    /// proxied service (add the output id here and a matching hostfwd entry below).
    /// VNC is deliberately not listed: QEMU serves its WebSocket listener natively
    /// (websocket= on -vnc, pool port VncWsPortIndex), so browsers connect to that
    /// port directly (see EnableVncView).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, int> WebSocketProxiedOutputs =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["rdp"] = RdpPortIndex,
        };

    /// <summary>
    /// Counter for per-session VNC loopback addresses (127.0.0.2, 127.0.0.3, …). The raw
    /// VNC TCP listener binds to these so it's never reachable from the network; each
    /// session needs a distinct address because display 0 always maps to TCP port 5900.
    /// Wraps within 127.0.0.2–254 (~253 concurrent sessions — far beyond realistic).
    /// </summary>
    private int _vncLoopbackCounter;

    private sealed record ActiveSession(
        StreamSession Session,
        QemuProcess Process,
        IReadOnlyList<int> Ports,
        string SessionDirectory);

    private readonly ConcurrentDictionary<string, ActiveSession> _sessions = new(StringComparer.Ordinal);

    /// <summary>Per-session working directory (ephemeral disk overlays) under the data directory.</summary>
    private string SessionsDirectory =>
        Path.Combine(Path.GetFullPath(stationOptions.Value.DataDirectory), "sessions");

    /// <inheritdoc/>
    public bool IsSupported => OperatingSystem.IsLinux();

    /// <inheritdoc/>
    public Task InitializeAsync(CancellationToken ct = default)
    {
        // Sessions and their QEMU processes don't survive a restart, so per-session overlays
        // are meaningless afterwards — sweep orphans left behind by a crash. (Once overlays
        // are persisted for save management, this sweep must keep the saved ones instead.)
        try
        {
            var dir = SessionsDirectory;
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
                logger.LogInformation("Removed orphaned session overlays from {SessionsDirectory}", dir);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to sweep orphaned session overlays in {SessionsDirectory}", SessionsDirectory);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task<StreamSession?> StartSessionAsync(string gameId, PackageRecord package, CancellationToken ct = default)
    {
        if (!IsSupported)
        {
            logger.LogWarning("Emulation is only supported on Linux (current: {Os})", Environment.OSVersion);
            return null;
        }

        if (package.State != PackageStateKind.Ready)
        {
            logger.LogWarning("Cannot start session for {GameId}: package state is {State}", gameId, package.State);
            return null;
        }

        var opts = options.Value;
        var qemuOpts = qemuOptions.Value;

        var gameBase = ResolveDiskImage(package.ContentRef, qemuOpts.GameDiskFileName);
        if (gameBase is null)
        {
            logger.LogWarning(
                "Cannot start session for {GameId}: no qcow2 disk image in package content '{ContentRef}' (expected '{DiskFileName}' or a single *.qcow2)",
                gameId,
                package.ContentRef,
                qemuOpts.GameDiskFileName);
            return null;
        }

        var kiosk = ResolveKiosk(qemuOpts.KioskId);
        if (kiosk is null || kiosk.State != KioskStateKind.Ready)
        {
            logger.LogWarning(
                "Cannot start session for {GameId}: no ready kiosk to mount ({Section}:KioskId = '{KioskId}')",
                gameId,
                QemuOptions.SectionName,
                qemuOpts.KioskId);
            return null;
        }

        var kioskBase = ResolveDiskImage(kiosk.ContentRef, qemuOpts.KioskDiskFileName);
        if (kioskBase is null)
        {
            logger.LogWarning(
                "Cannot start session for {GameId}: no qcow2 disk image in kiosk content '{ContentRef}' (expected '{DiskFileName}' or a single *.qcow2)",
                gameId,
                kiosk.ContentRef,
                qemuOpts.KioskDiskFileName);
            return null;
        }

        // This session's host ports for the RDP/Sunshine/Sunshine-API forwards — one pool
        // serves all of them (and anything added later), so concurrent sessions never collide.
        var portsNeeded = qemuOpts.EnableVncView ? PortsPerSessionWithVnc : PortsPerSession;
        IReadOnlyList<int> ports;
        try
        {
            ports = portPool.Allocate(portsNeeded);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Cannot start session for {GameId}: no free host ports", gameId);
            return null;
        }

        var session = new StreamSession
        {
            Id = Guid.NewGuid().ToString("N"),
            GameId = gameId,
            GameName = TryGetName(package.GameJson) ?? gameId,
            StartedAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow,
            Status = StreamStatus.Starting,
        };

        var outputs = new List<StreamOutput>
        {
            new(
                Id: "rdp",
                DisplayName: "RDP",
                ConnectionInfo: new Dictionary<string, string>
                {
                    ["host"] = opts.StreamHost,
                    ["port"] = ports[RdpPortIndex].ToString(),
                    // Browsers can't speak raw TCP: the station bridges this output's
                    // WebSocket to the host-forwarded port (see WebSocketProxiedOutputs).
                    ["webSocketPath"] = $"/api/stream/{session.Id}/ws/rdp",
                },
                RequiresPinPairing: false),
            new(
                Id: "sunshine",
                DisplayName: "Sunshine (Moonlight)",
                ConnectionInfo: new Dictionary<string, string>
                {
                    ["host"] = opts.StreamHost,
                    ["port"] = ports[SunshinePortIndex].ToString(),
                },
                RequiresPinPairing: true),
        };

        if (qemuOpts.EnableVncView)
        {
            outputs.Add(new(
                Id: "vnc-view",
                DisplayName: "Console (view-only, browser)",
                ConnectionInfo: new Dictionary<string, string>
                {
                    ["host"] = opts.StreamHost,
                    ["port"] = ports[VncWsPortIndex].ToString(),
                },
                RequiresPinPairing: false));
        }

        session.Outputs = outputs;

        // Per-session disk overlays over the shared base images. The bases stay read-only
        // (QEMU opens them through the backing chain), so concurrent sessions — even of the
        // same game — never contend for a qcow2 write lock.
        //
        // The overlays are ephemeral: they're deleted when the session stops, which discards
        // guest writes. A future save-management step can instead persist the overlay and
        // re-mount it when the player resumes — an overlay is much smaller than the base.
        var sessionDir = Path.Combine(SessionsDirectory, session.Id);
        try
        {
            Directory.CreateDirectory(sessionDir);
            await imageService.CreateOverlayAsync(gameBase, Path.Combine(sessionDir, "game.qcow2"), ct);
            await imageService.CreateOverlayAsync(kioskBase, Path.Combine(sessionDir, "kiosk.qcow2"), ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to create disk overlays for session {SessionId} ({GameId})", session.Id, gameId);
            portPool.Release(ports);
            TryDeleteSessionDirectory(sessionDir);
            return null;
        }

        var config = QemuInstanceConfig.FromOptions(qemuOpts)
            .WithName($"tms-{session.Id}")
            .WithDrive(KioskDriveId, Path.Combine(sessionDir, "kiosk.qcow2"))
            .WithDrive(GameDriveId, Path.Combine(sessionDir, "game.qcow2"), removable: true)
            .WithUserNetwork(new Dictionary<int, int>
            {
                [ports[RdpPortIndex]] = GuestRdpPort,
                [ports[SunshinePortIndex]] = GuestSunshinePort,
                [ports[SunshineApiPortIndex]] = GuestSunshineApiPort,
            });

        if (qemuOpts.EnableVncView)
        {
            // Raw VNC TCP on a per-session loopback address (never exposed); WebSocket
            // on all interfaces, port from the pool — this is what the browser connects to.
            // When audio is enabled, the VNC server also captures from the session's
            // audiodev, so guest sound rides the same WebSocket connection (QEMU's -259
            // audio pseudo-encoding) — no extra port or stream output.
            config.WithVncWebSocketLoopback(
                NextVncLoopbackHost(),
                "0.0.0.0",
                ports[VncWsPortIndex],
                qemuOpts.EnableAudio ? AudioDeviceId : null);
        }

        if (qemuOpts.EnableAudio)
        {
            // Emulated sound card on a dedicated audiodev. The default "none" driver
            // discards host-side output; VNC clients still get the audio via the capture
            // tap above. Use e.g. "pa" to also play on the host.
            config.WithAudioBackend(AudioDeviceId, qemuOpts.AudioDriver);
            config.WithAudioDevice(qemuOpts.AudioDevice, AudioDeviceId);
        }

        foreach (var device in qemuOpts.PciPassthroughDevices)
        {
            config.WithPciPassthrough(device);
        }

        if (!string.IsNullOrWhiteSpace(qemuOpts.ExtraArgsFile))
        {
            config.WithExtraArgsFile(qemuOpts.ExtraArgsFile);
        }

        QemuProcess process;
        try
        {
            process = qemuLauncher.Start(config);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to launch QEMU for session {SessionId} ({GameId})", session.Id, gameId);
            portPool.Release(ports);
            TryDeleteSessionDirectory(sessionDir);
            return null;
        }

        var active = new ActiveSession(session, process, ports, sessionDir);
        _sessions[session.Id] = active;
        process.Exited += (_, _) => OnProcessExited(session.Id);

        if (process.HasExited)
        {
            // Exited before the handler was attached (e.g. bad arguments).
            OnProcessExited(session.Id);
        }
        else
        {
            session.Status = StreamStatus.Running;
            logger.LogInformation(
                "Session {SessionId} for {GameId}: QEMU running (pid {Pid}, ports {Ports}, session dir {SessionDir})",
                session.Id,
                gameId,
                process.ProcessId,
                string.Join(", ", ports),
                sessionDir);
        }

        return session;
    }

    /// <inheritdoc/>
    public Task<bool> StopSessionAsync(string sessionId, CancellationToken ct = default)
    {
        if (!_sessions.TryRemove(sessionId, out var active))
        {
            return Task.FromResult(false);
        }

        active.Session.Status = StreamStatus.Stopped;
        CleanupSessionResources(active);
        logger.LogInformation("Session {SessionId} for {GameId} stopped", sessionId, active.Session.GameId);
        return Task.FromResult(true);
    }

    /// <inheritdoc/>
    public async Task<string?> SendSessionCommandAsync(string sessionId, string command, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sessionId, out var active))
        {
            return null;
        }

        string? type;
        string? pin;
        try
        {
            using var doc = JsonDocument.Parse(command);
            type = doc.RootElement.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString()
                : null;
            pin = doc.RootElement.TryGetProperty("pin", out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString()
                : null;
        }
        catch (JsonException)
        {
            return CommandError("invalid_command", "The command must be a JSON object.");
        }

        return type switch
        {
            "pair" => await ForwardPairPinAsync(active, pin, ct),
            _ => CommandError("unknown_command", "This backend does not implement the command."),
        };
    }

    /// <summary>
    /// Forwards a pairing PIN to the Sunshine instance inside the session's VM.
    /// The frontend sends { "type": "pair", "pin": "1234" }; Sunshine's REST API expects
    /// POST /api/pin with { "pairing_id", "pin", "name" } — the pairing_id comes from the
    /// pending pairing the Moonlight client opened (GET /api/pin). The API is HTTPS with a
    /// self-signed cert and HTTP basic auth (LocalEmulation:SunshineUsername/Password);
    /// non-browser requests without Origin/Referer headers are exempt from Sunshine's CSRF
    /// check. Sunshine's JSON response (e.g. {"status":true}) is returned verbatim.
    /// </summary>
    private async Task<string> ForwardPairPinAsync(ActiveSession active, string? pin, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(pin) || pin.Length != 4 || !pin.All(char.IsDigit))
        {
            return CommandError("invalid_pin", "A pair command needs a 4-digit numeric \"pin\".");
        }

        var opts = options.Value;
        if (string.IsNullOrWhiteSpace(opts.SunshineUsername) || string.IsNullOrWhiteSpace(opts.SunshinePassword))
        {
            return CommandError(
                "sunshine_not_configured",
                $"Set {LocalEmulationOptions.SectionName}:SunshineUsername and :SunshinePassword to the Sunshine web UI credentials.");
        }

        // The hostfwd binds all host interfaces, so the backend reaches the guest's Sunshine
        // API through loopback on this session's allocated host port.
        var baseUrl = $"https://127.0.0.1:{active.Ports[SunshineApiPortIndex]}";
        var client = httpClientFactory.CreateClient(SunshineHttpClientName);
        var auth = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{opts.SunshineUsername}:{opts.SunshinePassword}")));

        try
        {
            // Find the pending pairing this PIN is for (the Moonlight client initiated it).
            using var listRequest = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/pin");
            listRequest.Headers.Authorization = auth;
            using var listResponse = await client.SendAsync(listRequest, ct);
            var listBody = await listResponse.Content.ReadAsStringAsync(ct);
            if (!listResponse.IsSuccessStatusCode)
            {
                return CommandError(
                    "sunshine_error",
                    $"Sunshine GET /api/pin failed with {(int)listResponse.StatusCode}: {listBody}");
            }

            string? pairingId = null;
            string? clientName = null;
            using (var doc = JsonDocument.Parse(listBody))
            {
                if (doc.RootElement.TryGetProperty("pairings", out var pairings)
                    && pairings.ValueKind == JsonValueKind.Array
                    && pairings.GetArrayLength() > 0)
                {
                    var first = pairings[0];
                    if (first.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    {
                        pairingId = id.GetString();
                    }
                    if (first.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                    {
                        clientName = name.GetString();
                    }
                }
            }

            if (string.IsNullOrEmpty(pairingId))
            {
                return CommandError(
                    "no_pending_pairing",
                    "Sunshine has no pending pairing waiting for a PIN — start pairing from the Moonlight client first.");
            }

            var payload = JsonSerializer.Serialize(new
            {
                pairing_id = pairingId,
                pin,
                name = string.IsNullOrWhiteSpace(clientName) ? "emulation-station" : clientName,
            });
            using var pinRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/pin")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            pinRequest.Headers.Authorization = auth;
            using var pinResponse = await client.SendAsync(pinRequest, ct);
            var pinBody = await pinResponse.Content.ReadAsStringAsync(ct);
            if (!pinResponse.IsSuccessStatusCode)
            {
                return CommandError(
                    "sunshine_error",
                    $"Sunshine POST /api/pin failed with {(int)pinResponse.StatusCode}: {pinBody}");
            }

            logger.LogInformation(
                "Forwarded pairing PIN to Sunshine for session {SessionId} ({GameId}), pairing {PairingId}: {Response}",
                active.Session.Id, active.Session.GameId, pairingId, pinBody);
            return pinBody;
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Sunshine API unreachable for session {SessionId}", active.Session.Id);
            return CommandError("sunshine_unreachable", $"The Sunshine API in session {active.Session.Id} did not answer: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return CommandError("sunshine_timeout", "The Sunshine API did not answer in time (the VM may still be booting).");
        }
    }

    /// <summary>Synthesized error object for commands the session/backend can't serve (see <see cref="IEmulationBackend.SendSessionCommandAsync"/>).</summary>
    private static string CommandError(string code, string message) =>
        JsonSerializer.Serialize(new { error = new { code, message } });

    /// <inheritdoc/>
    public StreamSession? GetSession(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var active) ? active.Session : null;

    /// <inheritdoc/>
    public IReadOnlyList<StreamSession> ListSessions() =>
        _sessions.Values.Select(a => a.Session).OrderByDescending(s => s.StartedAt).ToList();

    /// <summary>
    /// Local TCP target for a WebSocket-proxied output (see <see cref="WebSocketProxiedOutputs"/>):
    /// the session's host-forwarded port on loopback — slirp hostfwd binds the IPv4 wildcard,
    /// so 127.0.0.1 reaches it. False for unknown outputs/sessions.
    /// </summary>
    public bool TryGetWebSocketProxyTarget(string sessionId, string outputId, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (!WebSocketProxiedOutputs.TryGetValue(outputId, out var index))
        {
            return false;
        }

        if (!_sessions.TryGetValue(sessionId, out var active) || index >= active.Ports.Count)
        {
            return false;
        }

        host = "127.0.0.1";
        port = active.Ports[index];
        return true;
    }

    /// <summary>Kills all session processes and removes their ephemeral overlays — the station is shutting down.</summary>
    public void Dispose()
    {
        foreach (var (sessionId, active) in _sessions)
        {
            try
            {
                CleanupSessionResources(active);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to clean up session {SessionId} during shutdown", sessionId);
            }
        }

        _sessions.Clear();
    }

    /// <summary>
    /// QEMU exited on its own (crash, bad arguments, guest shutdown). A session stopped via
    /// <see cref="StopSessionAsync"/> is already removed and cleaned up there.
    /// </summary>
    private void OnProcessExited(string sessionId)
    {
        try
        {
            if (!_sessions.TryGetValue(sessionId, out var active))
            {
                return;
            }

            if (active.Session.Status is StreamStatus.Stopped or StreamStatus.Failed)
            {
                return; // Already handled (the exit event can race the direct call at startup).
            }

            var exitCode = active.Process.ExitCode;
            active.Session.Status = exitCode == 0 ? StreamStatus.Stopped : StreamStatus.Failed;
            // The VM is gone — release its ports and overlays right away. The session record
            // stays visible with its terminal status until it's stopped or expires.
            CleanupSessionResources(active);
            logger.LogWarning(
                "QEMU for session {SessionId} ({GameId}) exited on its own with code {ExitCode}; session marked {Status}",
                sessionId,
                active.Session.GameId,
                exitCode,
                active.Session.Status);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error handling QEMU exit for session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// Releases a session's host ports and deletes its (ephemeral) overlay directory.
    /// Best-effort and idempotent — safe to call from the stop, crash and shutdown paths.
    /// </summary>
    private void CleanupSessionResources(ActiveSession active)
    {
        try
        {
            // Disposing kills the process if it is still running, then reaps it.
            active.Process.Dispose();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to kill QEMU for session {SessionId}", active.Session.Id);
        }

        portPool.Release(active.Ports);
        TryDeleteSessionDirectory(active.SessionDirectory);
    }

    private void TryDeleteSessionDirectory(string sessionDir)
    {
        try
        {
            if (Directory.Exists(sessionDir))
            {
                Directory.Delete(sessionDir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to delete session directory {SessionDirectory}", sessionDir);
        }
    }

    /// <summary>
    /// Resolves the qcow2 base image inside a content directory: the configured file name
    /// if present, otherwise the directory's single *.qcow2 file. Null when none matches.
    /// </summary>
    private static string? ResolveDiskImage(string contentRef, string diskFileName)
    {
        if (string.IsNullOrWhiteSpace(contentRef) || !Directory.Exists(contentRef))
        {
            return null;
        }

        var configured = Path.Combine(contentRef, diskFileName);
        if (File.Exists(configured))
        {
            return configured;
        }

        var candidates = Directory.EnumerateFiles(contentRef, "*.qcow2")
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>
    /// The kiosk to mount: the configured id when set, otherwise the first ready kiosk
    /// (ordered by id for determinism).
    /// </summary>
    private KioskRecord? ResolveKiosk(string kioskId)
    {
        var kiosks = packageStore.ListKiosks();
        if (!string.IsNullOrWhiteSpace(kioskId))
        {
            return kiosks.FirstOrDefault(k => string.Equals(k.Id, kioskId.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        return kiosks
            .Where(k => k.State == KioskStateKind.Ready)
            .OrderBy(k => k.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static string? TryGetName(string gameJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(gameJson);
            if (doc.RootElement.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
            {
                return name.GetString();
            }
        }
        catch (JsonException)
        {
            // Fall through
        }
        return null;
    }

    /// <summary>
    /// Next per-session VNC loopback address: 127.0.0.2, 127.0.0.3, … wrapping within
    /// 2–254. The whole 127/8 block is loopback on Linux, so the raw VNC TCP listener is
    /// never reachable from the network. Display 0 (TCP 5900) is safe because each
    /// session gets a distinct loopback IP.
    /// </summary>
    private string NextVncLoopbackHost()
    {
        var n = Interlocked.Increment(ref _vncLoopbackCounter);
        var last = ((n - 1) % 253) + 2;
        return $"127.0.0.{last}";
    }
}
