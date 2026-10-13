using System.Diagnostics;

namespace emulation_station.Services.Qemu;

/// <summary>
/// Starts QEMU processes from a <see cref="QemuInstanceConfig"/>. QEMU's stdout/stderr are
/// captured and forwarded to the log (stdout at debug, stderr at warning — QEMU is quiet
/// on stderr unless something is wrong).
/// </summary>
public sealed class QemuLauncher(ILogger<QemuLauncher> logger)
{
    /// <summary>
    /// Builds the command line from the config and starts the process.
    /// Throws (e.g. Win32Exception) when the binary is missing or the process can't start.
    /// </summary>
    public QemuProcess Start(QemuInstanceConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var arguments = config.BuildArguments();
        var startInfo = new ProcessStartInfo
        {
            FileName = config.BinaryPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var label = string.IsNullOrWhiteSpace(config.Name) ? "qemu" : $"qemu[{config.Name}]";
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                logger.LogDebug("{Label} stdout: {Line}", label, e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                logger.LogWarning("{Label} stderr: {Line}", label, e.Data);
            }
        };

        logger.LogInformation(
            "Starting QEMU ({Label}): {Binary} {Arguments}",
            label,
            config.BinaryPath,
            string.Join(" ", arguments));

        var qemu = new QemuProcess(process);
        try
        {
            qemu.Start();
        }
        catch
        {
            // e.g. the binary is missing — don't leak the Process handle.
            process.Dispose();
            throw;
        }

        logger.LogInformation("QEMU started ({Label}): pid {Pid}", label, qemu.ProcessId);
        return qemu;
    }
}
