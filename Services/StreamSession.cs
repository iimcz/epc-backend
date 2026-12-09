namespace emulation_station.Services;

/// <summary>A single stream output of a session (e.g. RDP, Sunshine), advertised to clients.</summary>
public sealed record StreamOutput(
    /// <summary>Output id, e.g. "rdp", "sunshine", "vnc-view".</summary>
    string Id,
    /// <summary>Human-readable name for the UI.</summary>
    string DisplayName,
    /// <summary>
    /// Connection details for the client. Values must be reachable from the client's
    /// network — an IP or DNS name, never localhost. Conventional keys: "host", "port".
    /// </summary>
    IReadOnlyDictionary<string, string> ConnectionInfo,
    /// <summary>True when the client must complete a PIN pairing handshake first (Sunshine).</summary>
    bool RequiresPinPairing);

/// <summary>A running stream session for a game, tracked by the emulation backend.</summary>
public sealed class StreamSession
{
    /// <summary>
    /// Session identity. Backend-generated and opaque — local: a GUID;
    /// oVirt: the VM id (stable across station restarts).
    /// </summary>
    public required string Id { get; init; }

    /// <summary>Id of the game package this session runs.</summary>
    public required string GameId { get; init; }

    /// <summary>Display name of the game (from GameJson), falling back to the id.</summary>
    public required string GameName { get; init; }

    /// <summary>When the session was started.</summary>
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>Current lifecycle status.</summary>
    public StreamStatus Status { get; set; }

    /// <summary>
    /// Stream outputs available on the running instance, populated by the backend
    /// once the instance is up (may be empty while Status == Starting).
    /// </summary>
    public IReadOnlyList<StreamOutput> Outputs { get; set; } = [];

    /// <summary>
    /// Last client ping. Initialized to StartedAt so a session gets a full lease before
    /// its first ping. Maintained by the station core (session-expiry policy);
    /// not interpreted by the emulation backend.
    /// </summary>
    public DateTimeOffset LastSeenAt { get; set; }
}

/// <summary>Lifecycle status of a stream session.</summary>
public enum StreamStatus
{
    /// <summary>Session is being created; outputs may not be populated yet.</summary>
    Starting,
    /// <summary>Session is up and streaming.</summary>
    Running,
    /// <summary>Stopped on request or by a clean emulator exit.</summary>
    Stopped,
    /// <summary>Failed (e.g. the emulator process exited with an error).</summary>
    Failed,
}
