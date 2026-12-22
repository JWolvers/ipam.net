namespace Ipam.Components;

/// <summary>
/// Per-table column sorting state. Clicking the active column toggles direction;
/// clicking a new column sorts ascending by it.
/// </summary>
public class TableSort<T>
{
    private readonly Func<string, Func<T, IComparable?>> _keys;
    private readonly ISet<string>? _validColumns;

    public string Column { get; private set; }
    public bool Descending { get; private set; }

    public TableSort(string defaultColumn, Func<string, Func<T, IComparable?>> keys, bool descending = false, ISet<string>? validColumns = null)
    {
        Column = defaultColumn;
        _keys = keys;
        Descending = descending;
        _validColumns = validColumns;
    }

    public void Toggle(string column)
    {
        if (Column == column) Descending = !Descending;
        else { Column = column; Descending = false; }
    }

    /// <summary>Restore a persisted sort; ignored when the column is not valid for this table.</summary>
    public void Restore(string? column, bool descending)
    {
        if (column != null && (_validColumns == null || _validColumns.Contains(column)))
        {
            Column = column;
            Descending = descending;
        }
    }

    public IEnumerable<T> Apply(IEnumerable<T> rows)
    {
        var key = _keys(Column);
        return Descending ? rows.OrderByDescending(key) : rows.OrderBy(key);
    }
}

/// <summary>Shared sort keys for device tables (name, mac, vendor, IPs, last seen, status).</summary>
public static class DeviceSort
{
    public static readonly Dictionary<string, Func<Ipam.Data.DeviceDto, IComparable?>> Keys = new()
    {
        ["name"] = d => (d.Name ?? d.Mac).ToLowerInvariant(),
        ["mac"] = d => string.Join(", ", d.Macs ?? new List<string> { d.Mac }),
        ["vendor"] = d => d.Vendor ?? "",
        ["ips"] = d => d.IpAddresses.Select(i => Ipam.Services.IpNet.ToUint(i.IpAddress)).OrderBy(x => x).FirstOrDefault(),
        ["lastseen"] = d => d.LastSeenAt,
        ["status"] = d => d.Online ? 1 : 0,
        ["site"] = d => string.Join(", ", d.SiteNames ?? new List<string>()),
    };

    public static TableSort<Ipam.Data.DeviceDto> Create(string defaultColumn, bool descending = false) =>
        new(defaultColumn, c => Keys[c], descending, new HashSet<string>(Keys.Keys));

    /// <summary>Display text for a MAC key — synthetic keys of MAC-less devices ("~…") show as —.</summary>
    public static string MacText(string? mac) =>
        string.IsNullOrEmpty(mac) || mac.StartsWith("~") ? "—" : mac;
}
