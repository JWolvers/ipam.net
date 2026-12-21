using System.Collections.Concurrent;
using System.Net.Sockets;

namespace Ipam.Services;

/// <summary>Parses port lists like "80,443,5900-5905" into individual port numbers.</summary>
public static class Ports
{
    public static List<int> Parse(string? spec)
    {
        var result = new List<int>();
        if (string.IsNullOrWhiteSpace(spec)) return result;
        foreach (var part in spec.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = part.IndexOf('-');
            if (dash > 0
                && int.TryParse(part[..dash], out var a)
                && int.TryParse(part[(dash + 1)..], out var b)
                && a >= 1 && b <= 65535 && a <= b)
            {
                for (int p = a; p <= b; p++) result.Add(p);
            }
            else if (int.TryParse(part, out var p) && p is >= 1 and <= 65535)
            {
                result.Add(p);
            }
        }
        return result.Distinct().OrderBy(x => x).ToList();
    }
}

public record PortLists(List<int> Scan, List<int> Vnc, List<int> Ssh, List<int> Http);

/// <summary>TCP-connect port scanner used to find open ports (SSH, HTTP, RDP, ...) on devices.</summary>
public class PortScanService
{
    public async Task<List<int>> ScanAsync(string ip, IReadOnlyCollection<int> ports, CancellationToken ct, int timeoutMs = 300, int maxDegree = 32)
    {
        var open = new ConcurrentBag<int>();
        using var sem = new SemaphoreSlim(maxDegree);
        var tasks = ports.Select(async port =>
        {
            await sem.WaitAsync(ct);
            try
            {
                using var client = new TcpClient();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeoutMs);
                var connect = client.ConnectAsync(ip, port, cts.Token).AsTask();
                var completed = await Task.WhenAny(connect, Task.Delay(Timeout.InfiniteTimeSpan, cts.Token));
                if (completed == connect && client.Connected)
                    open.Add(port);
            }
            catch
            {
                // closed / filtered — not open
            }
            finally
            {
                sem.Release();
            }
        });
        await Task.WhenAll(tasks);
        return open.OrderBy(x => x).ToList();
    }
}
