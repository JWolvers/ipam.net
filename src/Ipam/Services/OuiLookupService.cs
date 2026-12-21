using System.IO.Compression;
using System.Reflection;

namespace Ipam.Services;

/// <summary>
/// Looks up the manufacturer of a MAC address via the embedded IEEE OUI database
/// (Resources/oui.csv.gz, format: 24-bit OUI hex + tab + vendor name).
/// Works fully offline.
/// </summary>
public class OuiLookupService
{
    private readonly Dictionary<int, string> _ouis = new();

    public OuiLookupService()
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("oui.csv.gz", StringComparison.OrdinalIgnoreCase));
        if (name == null) return;

        using var stream = asm.GetManifestResourceStream(name)!;
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var tab = line.IndexOf('\t');
            if (tab != 6) continue;
            if (int.TryParse(line.Substring(0, 6), System.Globalization.NumberStyles.HexNumber, null, out var prefix))
                _ouis[prefix] = line.Substring(7);
        }
    }

    /// <summary>Returns the vendor for a MAC address, or null if the OUI is unknown.</summary>
    public string? VendorForMac(string mac)
    {
        if (!IpNet.IsValidMac(mac)) return null;
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length != 12) return null;
        var prefix = int.Parse(hex.Substring(0, 6), System.Globalization.NumberStyles.HexNumber);
        return _ouis.TryGetValue(prefix, out var vendor) ? vendor : null;
    }
}
