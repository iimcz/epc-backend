namespace emulation_station.Services;

public sealed record StreamOutput(
    string Id,                          // "rdp", "sunshine"
    string DisplayName,
    /// <summary>
    /// Connection details for the client. Values must be reachable from the client's
    /// network — an IP or DNS name, never localhost. Conventional keys: "host", "port".
    /// </summary>
    IReadOnlyDictionary<string, string> ConnectionInfo,
    bool RequiresPinPairing);

public sealed class StreamSession
{
    /// <summary>
    /// Session identity. Backend-generated and opaque — local: a GUID;
    /// oVirt: the VM id (stable across station restarts).
    /// </summary>
    public required string Id { get; init; }

    public required string GameId { get; init; }
    public required string GameName { get; init; }
    public DateTimeOffset StartedAt { get; init; }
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

public enum StreamStatus
{
    Starting,
    Running,
    Stopped,
    Failed,
}
