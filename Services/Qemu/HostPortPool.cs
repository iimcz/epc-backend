using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using emulation_station.Options;

namespace emulation_station.Services.Qemu;

/// <summary>
/// The station's pool of host ports for QEMU host-forwards (slirp <c>hostfwd</c> binds a
/// real host port, so concurrent sessions need distinct ports). One pool serves every
/// per-session forward — RDP, Sunshine, Sunshine API, and anything added later. Ports are
/// handed out from the configured range (LocalEmulation:Qemu:PortRangeStart/End) and
/// released when a session stops; a port is only handed out when it's free both in the
/// pool and on the machine (bind test), so a crashed station's orphans are skipped.
/// </summary>
public sealed class HostPortPool(IOptions<QemuOptions> options, ILogger<HostPortPool> logger)
{
    private readonly object _gate = new();
    private readonly HashSet<int> _allocated = [];

    /// <summary>
    /// Allocates <paramref name="count"/> distinct free ports from the range.
    /// Throws when the pool is exhausted.
    /// </summary>
    public IReadOnlyList<int> Allocate(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        var opts = options.Value;
        lock (_gate)
        {
            var ports = new List<int>(count);
            for (var port = opts.PortRangeStart; port <= opts.PortRangeEnd && ports.Count < count; port++)
            {
                if (_allocated.Contains(port) || !IsBindable(port))
                {
                    continue;
                }

                _allocated.Add(port);
                ports.Add(port);
            }

            if (ports.Count < count)
            {
                // Roll back the partial allocation.
                foreach (var port in ports)
                {
                    _allocated.Remove(port);
                }

                throw new InvalidOperationException(
                    $"Host port pool exhausted: needed {count} free port(s) in " +
                    $"{opts.PortRangeStart}-{opts.PortRangeEnd}, got {ports.Count}.");
            }

            logger.LogDebug(
                "Allocated host ports {Ports} from pool {Start}-{End}",
                string.Join(", ", ports),
                opts.PortRangeStart,
                opts.PortRangeEnd);
            return ports;
        }
    }

    /// <summary>Returns ports to the pool. Releasing unknown/already-released ports is a no-op.</summary>
    public void Release(IEnumerable<int> ports)
    {
        ArgumentNullException.ThrowIfNull(ports);
        lock (_gate)
        {
            foreach (var port in ports)
            {
                _allocated.Remove(port);
            }
        }
    }

    /// <summary>
    /// True when nothing on this machine is listening on the port. slirp hostfwd binds the
    /// IPv4 wildcard, so the probe binds the same. A small race remains between the probe
    /// and QEMU's own bind — QEMU would then fail to start and the session reports Failed.
    /// </summary>
    private static bool IsBindable(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
