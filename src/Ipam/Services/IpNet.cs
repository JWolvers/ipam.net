using System.Net;
using System.Net.Sockets;

namespace Ipam.Services;

/// <summary>IPv4 CIDR / MAC helpers.</summary>
public static class IpNet
{
    public static uint ToUint(string ip)
    {
        if (!IPAddress.TryParse(ip, out var addr) || addr.AddressFamily != AddressFamily.InterNetwork)
            throw new FormatException($"'{ip}' is not a valid IPv4 address.");
        var b = addr.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    public static string ToString(uint v) => $"{(v >> 24) & 255}.{(v >> 16) & 255}.{(v >> 8) & 255}.{v & 255}";

    public static bool IsValidIp(string ip) =>
        IPAddress.TryParse(ip, out var a) && a.AddressFamily == AddressFamily.InterNetwork;

    public static (uint Network, uint Mask, int Prefix) ParseCidr(string cidr)
    {
        var parts = cidr.Trim().Split('/');
        if (parts.Length != 2)
            throw new FormatException($"'{cidr}' is not a valid CIDR (expected e.g. 192.168.1.0/24).");
        var addr = ToUint(parts[0]);
        if (!int.TryParse(parts[1], out var p) || p < 0 || p > 32)
            throw new FormatException($"Invalid prefix length in '{cidr}'.");
        var mask = p == 0 ? 0u : (0xFFFFFFFFu << (32 - p));
        return (addr & mask, mask, p);
    }

    public static bool Contains(string cidr, string ip)
    {
        var (net, mask, _) = ParseCidr(cidr);
        return (ToUint(ip) & mask) == net;
    }

    /// <summary>Enumerates usable host addresses of a CIDR (capped at maxHosts).</summary>
    public static IEnumerable<string> Hosts(string cidr, int maxHosts = 4096)
    {
        var (net, mask, p) = ParseCidr(cidr);
        var broadcast = net | ~mask;
        uint first = p >= 31 ? net : net + 1;
        uint last = p >= 31 ? broadcast : broadcast - 1;
        long count = (long)(last - first + 1);
        if (count > maxHosts) count = maxHosts;
        for (long i = 0; i < count; i++)
            yield return ToString(first + (uint)i);
    }

    public static bool IsValidMac(string mac)
    {
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray());
        return hex.Length == 12;
    }

    /// <summary>Normalizes a MAC to upper-case colon-separated form, e.g. AA:BB:CC:DD:EE:FF.</summary>
    public static string NormalizeMac(string mac)
    {
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length != 12)
            throw new FormatException($"'{mac}' is not a valid MAC address.");
        return string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }

    /// <summary>URL-safe base64 key for a subnet network (used in the /subnet/n/{key} route).</summary>
    public static string SubnetKey(string network) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(network))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string SubnetKeyDecode(string key)
    {
        var s = key.Replace('-', '+').Replace('_', '/');
        while (s.Length % 4 != 0) s += "=";
        return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(s));
    }
}
