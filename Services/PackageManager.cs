using System.Text.Json;
using emulation_station.Storage;

namespace emulation_station.Services;

/// <summary>
/// Orchestrates package and kiosk imports on this machine. Implements the upsert semantics
/// from TMS_AGENT.md: same-ID import updates the package, same-URL re-import is a no-op,
/// and content is immutable per URL.
///
/// Downloads happen in the background; the gRPC import call returns immediately after
/// recording the intent, and progress is reported via list_meta_game/list_meta_kiosk.
/// </summary>
public sealed class PackageManager(
    IPackageStore store,
    ILogger<PackageManager> logger)
{
    // Track in-flight downloads so we don't start the same download twice.
    private readonly HashSet<string> _downloadingGames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _downloadingKiosks = new(StringComparer.Ordinal);
    private readonly object _downloadLock = new();

    /// <summary>
    /// Imports (or updates) a game package. Returns the error code for the gRPC response.
    /// </summary>
    public async Task<ImportOutcome> ImportGameAsync(
        string gameJson,
        string packageUrl,
        IReadOnlyList<string> allowedRoles,
        CancellationToken ct = default)
    {
        // Parse tolerantly: extract the id from the JSON. Unknown fields are ignored.
        var id = TryGetId(gameJson);
        if (string.IsNullOrWhiteSpace(id))
        {
            logger.LogWarning("Import received with unparseable game JSON or missing id");
            return ImportOutcome.InvalidRequest;
        }

        var existing = store.GetPackage(id);

        // Same URL re-import is a no-op: content is immutable per URL.
        if (existing is not null && existing.PackageUrl == packageUrl)
        {
            // If the previous download completed, the package is ready. If it was interrupted,
            // resume it.
            if (existing.State == PackageStateKind.Ready)
            {
                return ImportOutcome.Ok;
            }
            // Fall through to re-download.
        }

        var record = new PackageRecord
        {
            Id = id,
            GameJson = gameJson, // stored verbatim per TMS_AGENT.md
            PackageUrl = packageUrl,
            AllowedRoles = allowedRoles,
            State = PackageStateKind.Downloading,
            ProgressPercent = 0,
            ImportedAt = existing?.ImportedAt ?? DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            ContentRef = string.Empty, // set by provisioning once content is available
        };

        await store.UpsertPackageAsync(record, ct);

        // Kick off the download in the background.
        _ = DownloadGameAsync(record, ct);

        return ImportOutcome.Ok;
    }

    /// <summary>Imports (or updates) a kiosk. Same upsert semantics as games.</summary>
    public async Task<ImportOutcome> ImportKioskAsync(
        string kioskId,
        string kioskUrl,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(kioskId))
        {
            return ImportOutcome.InvalidRequest;
        }

        var existing = store.GetKiosk(kioskId);

        if (existing is not null && existing.KioskUrl == kioskUrl && existing.State == KioskStateKind.Ready)
        {
            return ImportOutcome.Ok;
        }

        var record = new KioskRecord
        {
            Id = kioskId,
            KioskUrl = kioskUrl,
            State = KioskStateKind.Downloading,
            ProgressPercent = 0,
            ImportedAt = existing?.ImportedAt ?? DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            ContentRef = string.Empty, // set by provisioning once content is available
        };

        await store.UpsertKioskAsync(record, ct);

        _ = DownloadKioskAsync(record, ct);

        return ImportOutcome.Ok;
    }

    /// <summary>Deletes a game package by ID. Returns whether it existed.</summary>
    public async Task<bool> DeleteGameAsync(string gameId, CancellationToken ct = default)
    {
        return await store.DeletePackageAsync(gameId, ct);
    }

    /// <summary>Deletes a kiosk by ID. Returns whether it existed.</summary>
    public async Task<bool> DeleteKioskAsync(string kioskId, CancellationToken ct = default)
    {
        return await store.DeleteKioskAsync(kioskId, ct);
    }

    private async Task DownloadGameAsync(PackageRecord record, CancellationToken ct)
    {
        lock (_downloadLock)
        {
            if (!_downloadingGames.Add(record.Id))
            {
                return; // already downloading
            }
        }

        try
        {
            var progress = new Progress<int>(percent =>
            {
                // Fire-and-forget progress update; the store is the source of truth for list_meta.
                _ = UpdateGameProgressAsync(record.Id, percent, ct);
            });

            var contentRef = await store.ProvisionPackageAsync(record, progress, ct);

            var updated = store.GetPackage(record.Id);
            if (updated is null)
            {
                return; // deleted while downloading
            }

            if (contentRef is not null)
            {
                await store.UpsertPackageAsync(
                    updated with { State = PackageStateKind.Ready, ProgressPercent = null, ContentRef = contentRef },
                    ct);
                logger.LogInformation("Package {Id} downloaded and ready", record.Id);
            }
            else
            {
                // URL not valid or unreachable - keep the record but mark it as waiting.
                // The admin UI will surface this; a re-import with a fresh URL will retry.
                await store.UpsertPackageAsync(
                    updated with { State = PackageStateKind.WaitingForDependencies, ProgressPercent = null },
                    ct);
                logger.LogWarning("Package {Id} download failed (URL not valid or unreachable)", record.Id);
            }
        }
        finally
        {
            lock (_downloadLock)
            {
                _downloadingGames.Remove(record.Id);
            }
        }
    }

    private async Task DownloadKioskAsync(KioskRecord record, CancellationToken ct)
    {
        lock (_downloadLock)
        {
            if (!_downloadingKiosks.Add(record.Id))
            {
                return;
            }
        }

        try
        {
            var progress = new Progress<int>(percent =>
            {
                _ = UpdateKioskProgressAsync(record.Id, percent, ct);
            });

            var contentRef = await store.ProvisionKioskAsync(record, progress, ct);

            var updated = store.GetKiosk(record.Id);
            if (updated is null)
            {
                return;
            }

            var success = contentRef is not null;
            await store.UpsertKioskAsync(
                updated with
                {
                    State = success ? KioskStateKind.Ready : KioskStateKind.Downloading,
                    ProgressPercent = success ? null : updated.ProgressPercent,
                    ContentRef = contentRef ?? updated.ContentRef,
                },
                ct);

            if (success)
            {
                logger.LogInformation("Kiosk {Id} downloaded and ready", record.Id);
            }
            else
            {
                logger.LogWarning("Kiosk {Id} download failed (URL not valid or unreachable)", record.Id);
            }
        }
        finally
        {
            lock (_downloadLock)
            {
                _downloadingKiosks.Remove(record.Id);
            }
        }
    }

    private async Task UpdateGameProgressAsync(string id, int percent, CancellationToken ct)
    {
        var record = store.GetPackage(id);
        if (record is not null && record.State == PackageStateKind.Downloading)
        {
            await store.UpsertPackageAsync(
                record with { ProgressPercent = percent },
                ct);
        }
    }

    private async Task UpdateKioskProgressAsync(string id, int percent, CancellationToken ct)
    {
        var record = store.GetKiosk(id);
        if (record is not null && record.State == KioskStateKind.Downloading)
        {
            await store.UpsertKioskAsync(
                record with { ProgressPercent = percent },
                ct);
        }
    }

    /// <summary>Tolerantly extracts the "id" field from a game JSON string.</summary>
    private static string? TryGetId(string gameJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(gameJson);
            if (doc.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            {
                return id.GetString();
            }
        }
        catch (JsonException)
        {
            // Fall through
        }
        return null;
    }

    /// <summary>Outcome of an import call, mapped to the gRPC ImportErrorCode.</summary>
    public enum ImportOutcome
    {
        /// <summary>Import accepted; the download proceeds in the background.</summary>
        Ok,
        /// <summary>Request was malformed (unparseable game JSON or missing id).</summary>
        InvalidRequest,
    }
}
