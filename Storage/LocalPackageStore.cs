using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using emulation_station.Options;

namespace emulation_station.Storage;

/// <summary>
/// File-based persistence for game packages and kiosks. All state lives as JSON files under
/// <c>{DataDirectory}/packages/</c> and <c>{DataDirectory}/kiosks/</c>, with downloaded content
/// alongside. An in-memory cache mirrors the on-disk state for fast reads; writes go through
/// a lock to keep the cache and disk consistent.
///
/// Layout:
///   {DataDirectory}/
///     packages/
///       {id}.json          — PackageRecord metadata
///       {id}/              — downloaded package content
///     kiosks/
///       {id}.json          — KioskRecord metadata
///       {id}/              — downloaded kiosk content
///     station.json         — device ID and other station-level state
/// </summary>
public sealed class LocalPackageStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        // Enums (PackageStateKind, KioskStateKind) are stored as strings, e.g. "Ready".
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _packagesDir;
    private readonly string _kiosksDir;
    private readonly string _stationFile;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ConcurrentDictionary<string, PackageRecord> _packages = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, KioskRecord> _kiosks = new(StringComparer.Ordinal);

    public LocalPackageStore(IOptions<StationOptions> options)
    {
        var dataDir = Path.GetFullPath(options.Value.DataDirectory);
        DataDirectory = dataDir;
        _packagesDir = Path.Combine(dataDir, "packages");
        _kiosksDir = Path.Combine(dataDir, "kiosks");
        _stationFile = Path.Combine(dataDir, "station.json");

        Directory.CreateDirectory(_packagesDir);
        Directory.CreateDirectory(_kiosksDir);
    }

    /// <summary>The absolute path to the data directory.</summary>
    public string DataDirectory { get; }

    // ── Station-level state ──────────────────────────────────────────────

    public async Task<string> GetOrCreateDeviceIdAsync(string configuredDeviceId, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(configuredDeviceId))
        {
            return NormalizeDeviceId(configuredDeviceId);
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (File.Exists(_stationFile))
            {
                var json = await File.ReadAllTextAsync(_stationFile, ct);
                var state = JsonSerializer.Deserialize<StationState>(json, JsonOptions);
                if (!string.IsNullOrWhiteSpace(state?.DeviceId))
                {
                    return state.DeviceId;
                }
            }

            // Derive a stable ID from the machine name so re-installs on the same host keep it.
            var deviceId = NormalizeDeviceId($"es-{Environment.MachineName}");
            await File.WriteAllTextAsync(
                _stationFile,
                JsonSerializer.Serialize(new StationState(deviceId), JsonOptions),
                ct);
            return deviceId;
        }
        finally
        {
            _lock.Release();
        }
    }

    // ── Package (game) CRUD ──────────────────────────────────────────────

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            _packages.Clear();
            _kiosks.Clear();

            foreach (var file in Directory.EnumerateFiles(_packagesDir, "*.json"))
            {
                var record = await ReadJsonAsync<PackageRecord>(file, ct);
                if (record is not null)
                {
                    // A package that was downloading when the station stopped is not ready.
                    if (record.State == PackageStateKind.Downloading)
                    {
                        record = record with { State = PackageStateKind.WaitingForDependencies };
                    }
                    _packages[record.Id] = record;
                }
            }

            foreach (var file in Directory.EnumerateFiles(_kiosksDir, "*.json"))
            {
                var record = await ReadJsonAsync<KioskRecord>(file, ct);
                if (record is not null)
                {
                    if (record.State == KioskStateKind.Downloading)
                    {
                        record = record with { State = KioskStateKind.Downloading };
                    }
                    _kiosks[record.Id] = record;
                }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public IReadOnlyList<PackageRecord> ListPackages() =>
        _packages.Values.OrderBy(p => p.Id, StringComparer.Ordinal).ToList();

    public PackageRecord? GetPackage(string id) =>
        _packages.TryGetValue(id, out var record) ? record : null;

    public async Task<PackageRecord> UpsertPackageAsync(PackageRecord record, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var file = PackageFilePath(record.Id);
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(record, JsonOptions), ct);
            _packages[record.Id] = record;
            return record;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> DeletePackageAsync(string id, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!_packages.TryRemove(id, out var record))
            {
                return false;
            }

            var file = PackageFilePath(id);
            if (File.Exists(file))
            {
                File.Delete(file);
            }

            var contentDir = Path.Combine(_packagesDir, SanitizeId(id));
            if (Directory.Exists(contentDir))
            {
                Directory.Delete(contentDir, recursive: true);
            }

            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Absolute path to a package's content directory.</summary>
    public string GetPackageContentPath(string id) =>
        Path.Combine(_packagesDir, SanitizeId(id));

    // ── Kiosk CRUD ───────────────────────────────────────────────────────

    public IReadOnlyList<KioskRecord> ListKiosks() =>
        _kiosks.Values.OrderBy(k => k.Id, StringComparer.Ordinal).ToList();

    public KioskRecord? GetKiosk(string id) =>
        _kiosks.TryGetValue(id, out var record) ? record : null;

    public async Task<KioskRecord> UpsertKioskAsync(KioskRecord record, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var file = KioskFilePath(record.Id);
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(record, JsonOptions), ct);
            _kiosks[record.Id] = record;
            return record;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> DeleteKioskAsync(string id, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!_kiosks.TryRemove(id, out var record))
            {
                return false;
            }

            var file = KioskFilePath(id);
            if (File.Exists(file))
            {
                File.Delete(file);
            }

            var contentDir = Path.Combine(_kiosksDir, SanitizeId(id));
            if (Directory.Exists(contentDir))
            {
                Directory.Delete(contentDir, recursive: true);
            }

            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Absolute path to a kiosk's content directory.</summary>
    public string GetKioskContentPath(string id) =>
        Path.Combine(_kiosksDir, SanitizeId(id));

    // ── Helpers ──────────────────────────────────────────────────────────

    private string PackageFilePath(string id) =>
        Path.Combine(_packagesDir, $"{SanitizeId(id)}.json");

    private string KioskFilePath(string id) =>
        Path.Combine(_kiosksDir, $"{SanitizeId(id)}.json");

    /// <summary>
    /// Sanitizes an ID for use as a file/directory name. IDs are expected to be simple
    /// slugs, but we guard against path traversal just in case.
    /// </summary>
    private static string SanitizeId(string id)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = id.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }

    private static string NormalizeDeviceId(string deviceId) =>
        deviceId.Trim().ToLowerInvariant();

    private static async Task<T?> ReadJsonAsync<T>(string path, CancellationToken ct) where T : class
    {
        try
        {
            var json = await File.ReadAllTextAsync(path, ct);
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (IOException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record StationState(string DeviceId);
}
