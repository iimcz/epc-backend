using System.IO.Compression;
using System.Net;
using emulation_station.Storage;

namespace emulation_station.Services;

/// <summary>
/// Downloads packages and kiosks from presigned URLs into the local data directory.
/// Reports progress via a callback so the gRPC layer can surface it in PackageState.
///
/// Downloads are atomic: content lands in a temp directory first, then moves into place.
/// This keeps a partially-downloaded package from being mistaken for a ready one.
/// </summary>
public sealed class DownloadService(IHttpClientFactory httpClientFactory, LocalPackageStore store, ILogger<DownloadService> logger)
{
    /// <summary>
    /// Downloads a package archive from <paramref name="url"/> into the package's content
    /// directory. Returns false if the URL is invalid or unreachable (maps to IMPORT_URL_NOT_VALID).
    /// </summary>
    public async Task<bool> DownloadPackageAsync(
        PackageRecord record,
        string url,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        var contentDir = store.GetPackageContentPath(record.Id);
        return await DownloadAndExtractAsync(url, contentDir, progress, ct);
    }

    /// <summary>Same as <see cref="DownloadPackageAsync"/> for kiosks.</summary>
    public async Task<bool> DownloadKioskAsync(
        KioskRecord record,
        string url,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        var contentDir = store.GetKioskContentPath(record.Id);
        return await DownloadAndExtractAsync(url, contentDir, progress, ct);
    }

    private async Task<bool> DownloadAndExtractAsync(
        string url,
        string targetDir,
        IProgress<int>? progress,
        CancellationToken ct)
    {
        // Stage into a sibling temp directory so a crash mid-download never leaves a
        // half-extracted package that looks ready.
        var tempDir = targetDir + ".download";
        var tempFile = Path.Combine(Path.GetDirectoryName(targetDir)!, $".{Path.GetFileName(targetDir)}.tmp");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetDir)!);

            var client = httpClientFactory.CreateClient();
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Download from {Url} failed with status {StatusCode}", url, response.StatusCode);
                return false;
            }

            var totalBytes = response.Content.Headers.ContentLength ?? -1;
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var file = File.Create(tempFile);

            var buffer = new byte[81920];
            long downloaded = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                downloaded += read;
                if (totalBytes > 0)
                {
                    progress?.Report((int)(downloaded * 100 / totalBytes));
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
                File.Move(tempFile, Path.Combine(tempDir, Path.GetFileName(url) is { Length: > 0 } name ? name : "package.bin"));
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
            logger.LogWarning(ex, "Download from {Url} failed: {Message}", url, ex.Message);
            return false;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // Timeout or aborted - treat as URL not valid from this machine's perspective.
            logger.LogWarning("Download from {Url} timed out or was aborted", url);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Unexpected error downloading from {Url}", url);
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
}
