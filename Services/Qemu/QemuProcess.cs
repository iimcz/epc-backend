using System.Diagnostics;

namespace emulation_station.Services.Qemu;

/// <summary>
/// A running QEMU process. Owns the underlying <see cref="Process"/>: disposing kills the
/// process if it is still running. The exit code is captured when the process exits, so
/// <see cref="ExitCode"/> stays readable after disposal.
/// </summary>
public sealed class QemuProcess : IDisposable
{
    private readonly Process _process;
    private int? _exitCode;

    internal QemuProcess(Process process)
    {
        _process = process;
        _process.Exited += (_, _) =>
        {
            try
            {
                _exitCode = _process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                // Disposed before the exit was observed; the code is lost but nobody is waiting.
                _exitCode ??= -1;
            }

            Exited?.Invoke(this, EventArgs.Empty);
        };
    }

    /// <summary>Raised when the process exits (on a thread-pool thread).</summary>
    public event EventHandler? Exited;

    /// <summary>OS process id of the QEMU process.</summary>
    public int ProcessId => _process.Id;

    /// <summary>True once the process has exited.</summary>
    public bool HasExited => _exitCode.HasValue;

    /// <summary>Process exit code, or null while the process is running.</summary>
    public int? ExitCode => _exitCode;

    /// <summary>Starts the process and begins draining its redirected output.</summary>
    internal void Start()
    {
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    /// <summary>Completes when the process exits.</summary>
    public Task WaitForExitAsync(CancellationToken ct = default) => _process.WaitForExitAsync(ct);

    /// <summary>Kills the process (and its process tree). No-op when it already exited.</summary>
    public void Kill()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
    }

    /// <summary>Kills the process if it is still running, then releases the handle.</summary>
    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }

        _process.Dispose();
    }
}
