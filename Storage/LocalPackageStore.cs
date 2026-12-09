using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using emulation_station.Options;

namespace emulation_station.Storage;

/// <summary>
/// File-based persistence for game packages and kiosks — the local implementation of
/// <see cref="IPackageStore"/>. All state lives as JSON files under
/// <c>{DataDirectory}/packages/</c> and <c>{DataDirectory}/kiosks/</c>, with downloaded content
/// alongside. An in-memory cache mirrors the on-disk state for fast reads; writes go through
/// a lock to keep the cache and disk consistent.
///
/// Content provisioning downloads from the record's URL and extracts into the content
/// directory; the returned content reference is the absolute content path.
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
public sealed class LocalPackageStore : IPackageStore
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
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<LocalPackageStore> _logger;

    public LocalPackageStore(
        IOptions<StationOptions> options,
        IHttpClientFactory httpClientFactory,
        ILogger<LocalPackageStore> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;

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

    /// <summary>
    /// Returns the configured device id, or loads/creates a stable one (persisted in
    /// station.json, derived from the machine name) when none is configured.
    /// </summary>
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

    /// <inheritdoc/>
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

    /// <inheritdoc/>
    public IReadOnlyList<PackageRecord> ListPackages() =>
        _packages.Values.OrderBy(p => p.Id, StringComparer.Ordinal).ToList();

    /// <inheritdoc/>
    public PackageRecord? GetPackage(string id) =>
        _packages.TryGetValue(id, out var record) ? record : null;

    /// <inheritdoc/>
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

    /// <inheritdoc/>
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
    private string GetPackageContentPath(string id) =>
        Path.Combine(_packagesDir, SanitizeId(id));

    // ── Kiosk CRUD ───────────────────────────────────────────────────────

    /// <inheritdoc/>
    public IReadOnlyList<KioskRecord> ListKiosks() =>
        _kiosks.Values.OrderBy(k => k.Id, StringComparer.Ordinal).ToList();

    /// <inheritdoc/>
    public KioskRecord? GetKiosk(string id) =>
        _kiosks.TryGetValue(id, out var record) ? record : null;

    /// <inheritdoc/>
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

    /// <inheritdoc/>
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
    private string GetKioskContentPath(string id) =>
        Path.Combine(_kiosksDir, SanitizeId(id));

    // ── Content provisioning (IPackageStore) ──────────────────────────────

    /// <summary>
    /// Downloads the package archive from the record's URL into the package's content
    /// directory. Returns the absolute content path (the local backend's content
    /// reference), or null if the URL is invalid or unreachable.
    /// </summary>
    public async Task<string?> ProvisionPackageAsync(
        PackageRecord record,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        var contentDir = GetPackageContentPath(record.Id);
        var success = await DownloadAndExtractAsync(record.PackageUrl, contentDir, "game.qcow2", progress, ct);
        return success ? contentDir : null;
    }

    /// <summary>Same as <see cref="ProvisionPackageAsync"/> for kiosks.</summary>
    public async Task<string?> ProvisionKioskAsync(
        KioskRecord record,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        var contentDir = GetKioskContentPath(record.Id);
        var success = await DownloadAndExtractAsync(record.KioskUrl, contentDir, "kiosk.qcow2", progress, ct);
        return success ? contentDir : null;
    }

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

    /// <summary>
    /// Downloads <paramref name="url"/> and extracts it into <paramref name="targetDir"/>,
    /// reporting progress 0-100. Atomic: content lands in a temp directory first, then
    /// moves into place, so a partially-downloaded package never looks ready.
    /// Returns false if the URL is invalid or unreachable.
    /// </summary>
    private async Task<bool> DownloadAndExtractAsync(
        string url,
        string targetDir,
        string fileName = "game.qcow2",
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        // Stage into a sibling temp directory so a crash mid-download never leaves a
        // half-extracted package that looks ready.
        var tempDir = targetDir + ".download";
        var tempFile = Path.Combine(Path.GetDirectoryName(targetDir)!, $".{Path.GetFileName(targetDir)}.tmp");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetDir)!);

            var client = _httpClientFactory.CreateClient();
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Download from {Url} failed with status {StatusCode}", url, response.StatusCode);
                return false;
            }

            var totalBytes = response.Content.Headers.ContentLength ?? -1;
            await using var source = await response.Content.ReadAsStreamAsync(ct);

            var buffer = new byte[81920];
            long downloaded = 0;
            int read;
            // The download handle must be closed before the extract/move step below:
            // File.Create opens with FileShare.None, so reopening the temp file fails
            // on Windows (Linux file locks are advisory, which is why only Windows
            // sees this).
            await using (var file = File.Create(tempFile))
            {
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    downloaded += read;
                    if (totalBytes > 0)
                    {
                        progress?.Report((int)(downloaded * 100 / totalBytes));
                    }
                }
            }

            progress?.Report(100);

            // Extract if it's a zip archive; otherwise treat as a single file.
            if (IsZipArchive(tempFile))
            {
                Directory.CreateDirectory(tempDir);
                ZipFile.ExtractToDirectory(tempFile, tempDir, overwriteFiles: true);
            }
            else
            {
                Directory.CreateDirectory(tempDir);
                File.Move(tempFile, Path.Combine(tempDir, fileName));
                tempFile = null!; // already moved
            }

            // Atomic swap: replace the target with the freshly downloaded content.
            if (Directory.Exists(targetDir))
            {
                Directory.Delete(targetDir, recursive: true);
            }
            Directory.Move(tempDir, targetDir);

            return true;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Download from {Url} failed: {Message}", url, ex.Message);
            return false;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // Timeout or aborted - treat as URL not valid from this machine's perspective.
            _logger.LogWarning("Download from {Url} timed out or was aborted", url);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Unexpected error downloading from {Url}", url);
            return false;
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort */ }
            }
            if (tempFile is not null && File.Exists(tempFile))
            {
                try { File.Delete(tempFile); } catch { /* best effort */ }
            }
        }
    }

    private static bool IsZipArchive(string path)
    {
        // ZIP magic number: PK\x03\x04 (or PK\x05\x06 for empty archives).
        Span<byte> header = stackalloc byte[4];
        using var fs = File.OpenRead(path);
        if (fs.Read(header) < 4)
        {
            return false;
        }
        return header[0] == 'P' && header[1] == 'K';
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
