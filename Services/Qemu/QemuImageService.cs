using System.Diagnostics;
using Microsoft.Extensions.Options;
using emulation_station.Options;

namespace emulation_station.Services.Qemu;

/// <summary>
/// Thin wrapper over the qemu-img binary. Currently used to create per-session qcow2
/// overlays backed by the shared, read-only base images — the overlay is what the session
/// writes to, so concurrent sessions never contend for a write lock on the base.
/// </summary>
public sealed class QemuImageService(IOptions<QemuOptions> options, ILogger<QemuImageService> logger)
{
    /// <summary>
    /// Creates a qcow2 overlay at <paramref name="overlayPath"/> backed by
    /// <paramref name="basePath"/>. The base image is only ever opened read-only (through
    /// the backing chain), so any number of sessions can share it.
    /// </summary>
    public async Task CreateOverlayAsync(string basePath, string overlayPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(basePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(overlayPath);

        var startInfo = new ProcessStartInfo
        {
            FileName = options.Value.QemuImgPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("create");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("qcow2");
        startInfo.ArgumentList.Add("-b");
        startInfo.ArgumentList.Add(basePath);
        startInfo.ArgumentList.Add("-F");
        startInfo.ArgumentList.Add("qcow2");
        startInfo.ArgumentList.Add(overlayPath);

        logger.LogDebug("Creating qcow2 overlay {Overlay} backed by {Base}", overlayPath, basePath);
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start '{options.Value.QemuImgPath}'.");

        var stdout = await process.StandardOutput.ReadToEndAsync(ct);
        var stderr = await process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"qemu-img failed (exit {process.ExitCode}): {(stderr.Length > 0 ? stderr : stdout).Trim()}");
        }
    }
}
