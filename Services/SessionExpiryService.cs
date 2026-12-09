using Microsoft.Extensions.Options;
using emulation_station.Options;

namespace emulation_station.Services;

/// <summary>
/// Stops stream sessions whose lease expired: a session is kept alive by client pings
/// (POST /api/stream/{sessionId}/ping refreshes StreamSession.LastSeenAt). When no ping
/// arrives within Station:SessionIdleTimeoutSeconds, the session is stopped via the
/// emulation backend — an orphaned VM/process must not consume resources forever.
/// The lease is per-session: any viewer's ping keeps the session alive.
/// </summary>
public sealed class SessionExpiryService(
    IEmulationBackend backend,
    IOptions<StationOptions> stationOptions,
    ILogger<SessionExpiryService> logger) : IHostedService
{
    private CancellationTokenSource? _cts;

    /// <summary>Starts the background sweeper that stops idle sessions (disabled when the timeout is 0).</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var timeoutSeconds = stationOptions.Value.SessionIdleTimeoutSeconds;
        if (timeoutSeconds <= 0)
        {
            logger.LogInformation("Session expiry is disabled (Station:SessionIdleTimeoutSeconds = 0)");
            return Task.CompletedTask;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = SweepLoopAsync(TimeSpan.FromSeconds(timeoutSeconds), _cts.Token);
        return Task.CompletedTask;
    }

    /// <summary>Stops the sweeper.</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        return Task.CompletedTask;
    }

    private async Task SweepLoopAsync(TimeSpan timeout, CancellationToken ct)
    {
        // Tick at a fraction of the timeout so expiry is noticed promptly.
        var interval = TimeSpan.FromSeconds(Math.Max(5, timeout.TotalSeconds / 4));
        logger.LogInformation(
            "Session expiry sweeper started: timeout {Timeout}s, sweep every {Interval}s",
            timeout.TotalSeconds,
            interval.TotalSeconds);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            foreach (var session in backend.ListSessions())
            {
                if (now - session.LastSeenAt > timeout)
                {
                    logger.LogInformation(
                        "Session {SessionId} for {GameId} expired (last seen {LastSeen:o}), stopping",
                        session.Id,
                        session.GameId,
                        session.LastSeenAt);
                    await backend.StopSessionAsync(session.Id, ct);
                }
            }
        }
    }
}
