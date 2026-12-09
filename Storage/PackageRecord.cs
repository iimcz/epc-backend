namespace emulation_station.Storage;

/// <summary>
/// A game package stored on this machine. Persisted as JSON in the data directory.
/// The GameJson is stored verbatim (see TMS_AGENT.md: copy-from-PC relies on it).
/// </summary>
public sealed record PackageRecord
{
    /// <summary>Package identifier, parsed from GameJson.id.</summary>
    public required string Id { get; init; }

    /// <summary>The exact JSON string received via import_game. Stored and returned verbatim.</summary>
    public required string GameJson { get; init; }

    /// <summary>The URL the package was downloaded from. Same URL = no-op on re-import.</summary>
    public required string PackageUrl { get; init; }

    /// <summary>Roles allowed to play this package (from the import request).</summary>
    public IReadOnlyList<string> AllowedRoles { get; init; } = [];

    /// <summary>Current lifecycle state (download progress / readiness).</summary>
    public PackageStateKind State { get; set; } = PackageStateKind.Downloading;

    /// <summary>Download progress 0-100, only meaningful while State == Downloading.</summary>
    public int? ProgressPercent { get; set; }

    /// <summary>When the package was first imported.</summary>
    public DateTimeOffset ImportedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>When the package was last updated (re-imported with a new URL).</summary>
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Opaque, backend-defined reference to the content, produced by provisioning
    /// (IPackageStore.ProvisionPackageAsync). The local backend uses the absolute path
    /// under DataDirectory/packages/; remote backends use e.g. a VM/disk ID.
    /// Empty until provisioned.
    /// </summary>
    public string ContentRef { get; init; } = string.Empty;
}

/// <summary>
/// A kiosk stored on this machine. Persisted as JSON in the data directory.
/// </summary>
public sealed record KioskRecord
{
    /// <summary>Kiosk identifier.</summary>
    public required string Id { get; init; }

    /// <summary>The URL the kiosk was downloaded from. Same URL = no-op on re-import.</summary>
    public required string KioskUrl { get; init; }

    /// <summary>Current lifecycle state.</summary>
    public KioskStateKind State { get; set; } = KioskStateKind.Downloading;

    /// <summary>Download progress 0-100, only meaningful while State == Downloading.</summary>
    public int? ProgressPercent { get; set; }

    /// <summary>When the kiosk was first imported.</summary>
    public DateTimeOffset ImportedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>When the kiosk was last updated (re-imported with a new URL).</summary>
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Opaque, backend-defined reference to the content, produced by provisioning
    /// (IPackageStore.ProvisionKioskAsync). The local backend uses the absolute path
    /// under DataDirectory/kiosks/; remote backends use e.g. a VM/disk ID.
    /// Empty until provisioned.
    /// </summary>
    public string ContentRef { get; init; } = string.Empty;
}
