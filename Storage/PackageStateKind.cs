namespace emulation_station.Storage;

/// <summary>
/// Lifecycle state of a package (game or kiosk) on this machine. Mirrors the proto
/// PackageState.Kind / KioskState.Kind enums so the gRPC layer can map directly.
/// </summary>
public enum PackageStateKind
{
    /// <summary>Content is being downloaded.</summary>
    Downloading,
    /// <summary>Download failed or was interrupted; a re-import with a fresh URL retries.</summary>
    WaitingForDependencies,
    /// <summary>Content is provisioned and the package can be played.</summary>
    Ready,
}

/// <summary>Kiosk-specific state - no WaitingForDependencies phase.</summary>
public enum KioskStateKind
{
    /// <summary>Content is being downloaded.</summary>
    Downloading,
    /// <summary>Content is provisioned.</summary>
    Ready,
}
