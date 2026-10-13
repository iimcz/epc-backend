using System.Collections.Concurrent;
using emulation_station.Storage;

namespace emulation_station.Services;

/// <summary>
/// Manages active game streaming sessions. On Linux this launches the emulator with the
/// package's content; on other platforms it reports as unavailable (the actual emulation
/// is Linux-only per the project requirements).
///
/// Sessions are tracked in memory; the UI polls for status. A session ends when the
/// emulator process exits or the user stops it.
/// </summary>
public sealed class StreamService(ILogger<StreamService> logger)
{
    private readonly ConcurrentDictionary<string, StreamSession> _sessions = new(StringComparer.Ordinal);

    public bool IsEmulationSupported => OperatingSystem.IsLinux();

    public StreamSession? GetSession(string gameId) =>
        _sessions.TryGetValue(gameId, out var session) ? session : null;

    public IReadOnlyList<StreamSession> ListSessions() =>
        _sessions.Values.OrderBy(s => s.GameId, StringComparer.Ordinal).ToList();

    /// <summary>
    /// Starts a streaming session for a game. Returns null if the game is not ready or
    /// emulation is not supported on this platform.
    /// </summary>
    public StreamSession? StartSession(string gameId, PackageRecord package)
    {
        if (!IsEmulationSupported)
        {
            logger.LogWarning("Emulation is only supported on Linux (current: {Os})", Environment.OSVersion);
            return null;
        }

        if (package.State != PackageStateKind.Ready)
        {
            logger.LogWarning("Cannot start session for {GameId}: package state is {State}", gameId, package.State);
            return null;
        }

        var session = new StreamSession
        {
            GameId = gameId,
            GameName = TryGetName(package.GameJson) ?? gameId,
            StartedAt = DateTimeOffset.UtcNow,
            Status = StreamStatus.Starting,
        };

        if (!_sessions.TryAdd(gameId, session))
        {
            return _sessions[gameId];
        }

        // TODO: Actually launch the emulator process. This is the Linux-only emulation
        // integration point. For now we just mark it as running.
        _ = RunEmulatorAsync(session, package);

        return session;
    }

    public bool StopSession(string gameId)
    {
        if (!_sessions.TryRemove(gameId, out var session))
        {
            return false;
        }

        session.Status = StreamStatus.Stopped;
        logger.LogInformation("Session for {GameId} stopped", gameId);
        return true;
    }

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
            while (_sessions.TryGetValue(session.GameId, out var current) && current.Status == StreamStatus.Running)
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Emulator session for {GameId} failed", session.GameId);
            session.Status = StreamStatus.Failed;
        }
    }

    private static string? TryGetName(string gameJson)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(gameJson);
            if (doc.RootElement.TryGetProperty("name", out var name) && name.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                return name.GetString();
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Fall through
        }
        return null;
    }
}

public sealed class StreamSession
{
    public required string GameId { get; init; }
    public required string GameName { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public StreamStatus Status { get; set; }
}

public enum StreamStatus
{
    Starting,
    Running,
    Stopped,
    Failed,
}
