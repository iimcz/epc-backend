using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Options;
using emulation_station.Options;
using emulation_station.Storage;

namespace emulation_station.Services;

/// <summary>
/// Local emulation backend: runs the emulator as a process on this machine (Linux-only;
/// <see cref="IsSupported"/> gates on the OS). Sessions are tracked in memory, keyed by
/// session id — a game may have several concurrent sessions. The actual emulator launch
/// is the Linux-only integration point (filled in Phase 3); for now a session is marked
/// running until stopped.
/// </summary>
public sealed class LocalEmulationBackend(
    IOptions<LocalEmulationOptions> options,
    ILogger<LocalEmulationBackend> logger) : IEmulationBackend
{
    private readonly ConcurrentDictionary<string, StreamSession> _sessions = new(StringComparer.Ordinal);

    public bool IsSupported => OperatingSystem.IsLinux();

    public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<StreamSession?> StartSessionAsync(string gameId, PackageRecord package, CancellationToken ct = default)
    {
        if (!IsSupported)
        {
            logger.LogWarning("Emulation is only supported on Linux (current: {Os})", Environment.OSVersion);
            return Task.FromResult<StreamSession?>(null);
        }

        if (package.State != PackageStateKind.Ready)
        {
            logger.LogWarning("Cannot start session for {GameId}: package state is {State}", gameId, package.State);
            return Task.FromResult<StreamSession?>(null);
        }

        var opts = options.Value;
        var outputs = new List<StreamOutput>
        {
            new(
                Id: "rdp",
                DisplayName: "RDP",
                ConnectionInfo: new Dictionary<string, string>
                {
                    ["host"] = opts.StreamHost,
                    ["port"] = opts.RdpHostPort.ToString(),
                },
                RequiresPinPairing: false),
            new(
                Id: "sunshine",
                DisplayName: "Sunshine (Moonlight)",
                ConnectionInfo: new Dictionary<string, string>
                {
                    ["host"] = opts.StreamHost,
                    ["port"] = opts.SunshineHostPort.ToString(),
                },
                RequiresPinPairing: true),
        };

        var session = new StreamSession
        {
            Id = Guid.NewGuid().ToString("N"),
            GameId = gameId,
            GameName = TryGetName(package.GameJson) ?? gameId,
            StartedAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow,
            Status = StreamStatus.Starting,
            Outputs = outputs,
        };

        _sessions[session.Id] = session;

        // TODO: Actually launch the emulator process. This is the Linux-only emulation
        // integration point (Phase 3). For now we just mark it as running.
        _ = RunEmulatorAsync(session, package);

        return Task.FromResult<StreamSession?>(session);
    }

    public Task<bool> StopSessionAsync(string sessionId, CancellationToken ct = default)
    {
        if (!_sessions.TryRemove(sessionId, out var session))
        {
            return Task.FromResult(false);
        }

        session.Status = StreamStatus.Stopped;
        logger.LogInformation("Session {SessionId} for {GameId} stopped", sessionId, session.GameId);
        return Task.FromResult(true);
    }

    public Task<string?> SendSessionCommandAsync(string sessionId, string command, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(sessionId, out _))
        {
            return Task.FromResult<string?>(null);
        }

        // No commands are implemented yet (pair forwarding lands in Phase 3 with the
        // Sunshine API credentials). Unknown commands get a synthesized error object.
        logger.LogWarning("Unknown session command for {SessionId}: {Command}", sessionId, command);
        return Task.FromResult<string?>(
            """{"error":{"code":"unknown_command","message":"This backend does not implement the command."}}""");
    }

    public StreamSession? GetSession(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var session) ? session : null;

    public IReadOnlyList<StreamSession> ListSessions() =>
        _sessions.Values.OrderByDescending(s => s.StartedAt).ToList();

    private async Task RunEmulatorAsync(StreamSession session, PackageRecord package)
    {
        try
        {
            session.Status = StreamStatus.Running;

            // Placeholder: actual emulator launch goes here (Linux-only).
            // The package content is referenced by package.ContentRef (local backend: absolute path).
            logger.LogInformation(
                "Emulator would launch for {GameId} with content at {ContentRef}",
                session.GameId,
                package.ContentRef);

            // Simulate a running session until stopped.
            while (_sessions.TryGetValue(session.Id, out var current) && current.Status == StreamStatus.Running)
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Emulator session {SessionId} for {GameId} failed", session.Id, session.GameId);
            session.Status = StreamStatus.Failed;
        }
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
}
