using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.NetworkInformation;

namespace Ipam.Services;

public class PingService
{
    public async Task<bool> IsOnlineAsync(string ip, int timeoutMs = 800)
    {
        try
        {
            // On Linux .NET uses unprivileged ICMP "ping sockets" (SOCK_DGRAM) when the host's
            // net.ipv4.ping_group_range allows it — no NET_RAW/capability needed.
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(ip, timeoutMs);
            return reply.Status == IPStatus.Success;
        }
        catch (PingException)
        {
            // Socket not permitted (e.g. ping_group_range doesn't cover us): fall back to the
            // system ping binary, which is usually setcap cap_net_raw / setuid and works unprivileged.
            if (OperatingSystem.IsWindows()) return false;
            return await SystemPingAsync(ip, timeoutMs);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> SystemPingAsync(string ip, int timeoutMs)
    {
        try
        {
            var args = OperatingSystem.IsWindows()
                ? $"-n 1 -w {timeoutMs} {ip}"
                : $"-c 1 -W {Math.Max(1, timeoutMs / 1000)} {ip}";
            var psi = new ProcessStartInfo("ping", args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            using var cts = new CancellationTokenSource(timeoutMs + 2000);
            await proc.WaitForExitAsync(cts.Token);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Pings many addresses in parallel and returns the ones that answered.</summary>
    public async Task<List<string>> SweepAsync(IEnumerable<string> ips, int timeoutMs = 800, int maxDegree = 128)
    {
        var online = new ConcurrentBag<string>();
        using var sem = new SemaphoreSlim(maxDegree);
        var tasks = ips.Distinct().Select(async ip =>
        {
            await sem.WaitAsync();
            try
            {
                if (await IsOnlineAsync(ip, timeoutMs)) online.Add(ip);
            }
            finally
            {
                sem.Release();
            }
        });
        await Task.WhenAll(tasks);
        return online.ToList();
    }
}
