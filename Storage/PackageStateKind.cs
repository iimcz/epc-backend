namespace emulation_station.Storage;

/// <summary>
/// Lifecycle state of a package (game or kiosk) on this machine. Mirrors the proto
/// PackageState.Kind / KioskState.Kind enums so the gRPC layer can map directly.
/// </summary>
public enum PackageStateKind
{
    Downloading,
    WaitingForDependencies,
    Ready,
}

/// <summary>Kiosk-specific state - no WaitingForDependencies phase.</summary>
public enum KioskStateKind
{
    Downloading,
    Ready,
}
