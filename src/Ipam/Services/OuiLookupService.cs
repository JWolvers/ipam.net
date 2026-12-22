using System.IO.Compression;
using System.Reflection;

namespace Ipam.Services;

/// <summary>
/// Looks up the manufacturer of a MAC address via the embedded IEEE OUI database
/// (Resources/oui.csv.gz, format: hex prefix of 6-9 chars + tab + vendor name —
/// merged MA-L 24-bit, MA-M 28-bit and MA-S 36-bit registries, longest match wins).
/// Works fully offline. Rebuild with scripts/update-oui-db.ps1.
/// </summary>
public class OuiLookupService
{
    private readonly Dictionary<string, string> _ouis = new();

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
            if (tab < 6 || tab > 9) continue; // prefix is 6-9 hex chars (24/28/32/36-bit)
            _ouis[line.Substring(0, tab).ToUpperInvariant()] = line.Substring(tab + 1);
        }
    }

    /// <summary>Returns the vendor for a MAC address, or null if the OUI is unknown.</summary>
    public string? VendorForMac(string mac)
    {
        if (!IpNet.IsValidMac(mac)) return null;
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length != 12) return null;
        // longest-prefix match: MA-S (36-bit, 9 hex) > MA-M (28-bit, 7) > MA-L (24-bit, 6)
        for (var len = 9; len >= 6; len--)
            if (_ouis.TryGetValue(hex.Substring(0, len), out var vendor))
                return vendor;
        return null;
    }
}
