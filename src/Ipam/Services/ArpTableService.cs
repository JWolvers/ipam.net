namespace Ipam.Services;

/// <summary>
/// Reads the local ARP / neighbour table (IP -> MAC). Needs no special permissions.
/// Note: this is only useful when the app runs in the LAN's own network namespace —
/// directly on the host, or in a bridged LXC (Proxmox vmbr0) — where the table actually
/// contains LAN devices.
/// </summary>
public class ArpTableService
{
    private static readonly System.Text.RegularExpressions.Regex WindowsArpLine = new(
        @"(\d{1,3}(?:\.\d{1,3}){3})\s+([0-9a-fA-F]{2}(?:[-:][0-9a-fA-F]{2}){5})",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    public IReadOnlyDictionary<string, string> GetArpTable()
    {
        var map = new Dictionary<string, string>();

        try
        {
            if (File.Exists("/proc/net/arp"))
            {
                foreach (var line in File.ReadLines("/proc/net/arp").Skip(1))
                {
                    var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (f.Length >= 4 && IpNet.IsValidIp(f[0]) && IpNet.IsValidMac(f[3]))
                        map[f[0]] = IpNet.NormalizeMac(f[3]);
                }
                return map;
            }
        }
        catch { /* fall through */ }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("arp", "-a")
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = System.Diagnostics.Process.Start(psi)!;
                var output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit();
                foreach (System.Text.RegularExpressions.Match m in WindowsArpLine.Matches(output))
                    map[m.Groups[1].Value] = IpNet.NormalizeMac(m.Groups[2].Value);
                return map;
            }
            catch { /* fall through */ }
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("ip", "neigh show")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit();
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (f.Length >= 5 && f[2] == "lladdr" && IpNet.IsValidIp(f[0]) && IpNet.IsValidMac(f[4]))
                    map[f[0]] = IpNet.NormalizeMac(f[4]);
            }
        }
        catch { /* no arp source available */ }

        return map;
    }
}
