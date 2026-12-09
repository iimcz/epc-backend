using emulation_station.Storage;

namespace emulation_station.Services;

/// <summary>
/// The emulation seam: session lifecycle, stream outputs, and session commands.
/// The local implementation (<see cref="LocalEmulationBackend"/>) launches emulator
/// processes on this machine (Linux-only); a remote implementation (e.g. oVirt) drives
/// VMs through an API and reports their state.
/// </summary>
public interface IEmulationBackend
{
    /// <summary>False when this backend can't run here (UI gets 501 on start).</summary>
    bool IsSupported { get; }

    /// <summary>Startup hook: acquire credentials, re-sync sessions after a restart.</summary>
    Task InitializeAsync(CancellationToken ct = default);

    /// <summary>
    /// Starts a NEW session for a ready package and returns it (with its session id).
    /// Each call creates a session — the backend does not enforce one per game.
    /// Returns null if the package isn't ready or the session can't start.
    /// </summary>
    Task<StreamSession?> StartSessionAsync(string gameId, PackageRecord package, CancellationToken ct = default);

    /// <summary>Stops a session by id. False = no such session.</summary>
    Task<bool> StopSessionAsync(string sessionId, CancellationToken ct = default);

    /// <summary>
    /// Sends a JSON-encoded command to a session and returns the session's JSON
    /// response verbatim. The command vocabulary and response shape are
    /// backend-defined (e.g. pair: { "type": "pair", "pin": "1234" }).
    /// Returns null only when there is no active session with that id. If the backend
    /// cannot obtain a response from the session, it returns a synthesized error
    /// object: { "error": { "code": "...", "message": "..." } }.
    /// </summary>
    Task<string?> SendSessionCommandAsync(string sessionId, string command, CancellationToken ct = default);

    /// <summary>Returns the active session with that id, or null when no such session exists.</summary>
    StreamSession? GetSession(string sessionId);

    /// <summary>All active sessions, ordered by StartedAt, newest first.</summary>
    IReadOnlyList<StreamSession> ListSessions();

    /// <summary>
    /// Resolves the local TCP target behind a WebSocket-proxied stream output, for backends
    /// that bridge browser WebSocket connections to a session port themselves. The local
    /// backend bridges raw-TCP host forwards (e.g. RDP) on loopback; VNC's WebSocket is
    /// served natively by QEMU and is not proxied. The default implementation reports no
    /// proxy target, so other backends don't have to implement this.
    /// </summary>
    bool TryGetWebSocketProxyTarget(string sessionId, string outputId, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        return false;
    }
}
