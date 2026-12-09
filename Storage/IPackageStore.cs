namespace emulation_station.Storage;

/// <summary>
/// File management for packages and kiosks: record persistence and content provisioning.
/// The local implementation (<see cref="LocalPackageStore"/>) stores JSON records and
/// downloaded content under the data directory; a remote implementation (e.g. oVirt)
/// keeps records/content in the remote system and only caches what list_meta needs.
/// </summary>
public interface IPackageStore
{
    /// <summary>Hydrates the in-memory view at startup (local: read JSON files).</summary>
    Task LoadAsync(CancellationToken ct = default);

    // ── Package records ──
    /// <summary>All package records, ordered by id.</summary>
    IReadOnlyList<PackageRecord> ListPackages();
    /// <summary>The package with that id, or null.</summary>
    PackageRecord? GetPackage(string id);
    /// <summary>Creates or replaces a package record (persisted).</summary>
    Task<PackageRecord> UpsertPackageAsync(PackageRecord record, CancellationToken ct = default);
    /// <summary>Deletes the record and its content. False when no such package exists.</summary>
    Task<bool> DeletePackageAsync(string id, CancellationToken ct = default);

    // ── Kiosk records ──
    /// <summary>All kiosk records, ordered by id.</summary>
    IReadOnlyList<KioskRecord> ListKiosks();
    /// <summary>The kiosk with that id, or null.</summary>
    KioskRecord? GetKiosk(string id);
    /// <summary>Creates or replaces a kiosk record (persisted).</summary>
    Task<KioskRecord> UpsertKioskAsync(KioskRecord record, CancellationToken ct = default);
    /// <summary>Deletes the record and its content. False when no such kiosk exists.</summary>
    Task<bool> DeleteKioskAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Makes the record's content available to the emulation backend, sourcing it from
    /// the record's URL. Reports progress 0-100. Returns an opaque, backend-defined
    /// content reference to persist on the record, or null if the URL is not
    /// valid/reachable (maps to IMPORT_URL_NOT_VALID / WaitingForDependencies).
    /// </summary>
    Task<string?> ProvisionPackageAsync(PackageRecord record, IProgress<int>? progress, CancellationToken ct = default);
    /// <summary>Same as <see cref="ProvisionPackageAsync"/>, for a kiosk record.</summary>
    Task<string?> ProvisionKioskAsync(KioskRecord record, IProgress<int>? progress, CancellationToken ct = default);
}
