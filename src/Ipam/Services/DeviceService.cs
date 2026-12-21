using Ipam.Data;
using Microsoft.EntityFrameworkCore;

namespace Ipam.Services;

public class IpConflictException : Exception
{
    public IpConflictException(string message) : base(message) { }
}

/// <summary>All device/subnet mutations and queries used by the UI.</summary>
public class DeviceService
{
    private readonly IpamDbContext _db;
    private readonly IpamSettings _settings;
    private readonly OuiLookupService _oui;
    private readonly VncScreenshotService _vnc;

    public DeviceService(IpamDbContext db, IpamSettings settings, OuiLookupService oui, VncScreenshotService vnc)
    {
        _db = db;
        _settings = settings;
        _oui = oui;
        _vnc = vnc;
    }

    private bool IsOnline(DateTime? lastSeen) =>
        lastSeen.HasValue && DateTime.UtcNow - lastSeen.Value <= TimeSpan.FromSeconds(_settings.OnlineWindowSeconds);

    private static string Describe(Device d) =>
        string.IsNullOrWhiteSpace(d.Name) ? $"unnamed device {d.Mac}" : $"{d.Name} ({d.Mac})";

    public const string ScanPortsKey = "scan_ports";
    public const string VncPortsKey = "vnc_ports";
    public const string HttpPortsKey = "http_ports";
    public const string DefaultVncPasswordKey = "vnc_default_password";
    public const string DefaultScanPorts = "22,80,443,445,3389,5900-5905,8000,8080,8081,8443,8888";
    public const string DefaultVncPorts = "5900-5905";
    public const string DefaultHttpPorts = "80,443,8000,8080,8081,8443,8888";

    public async Task<PortLists> GetPortListsAsync()
    {
        var scan = await GetSettingAsync(ScanPortsKey);
        var vnc = await GetSettingAsync(VncPortsKey);
        var http = await GetSettingAsync(HttpPortsKey);
        return new PortLists(
            Ports.Parse(string.IsNullOrWhiteSpace(scan) ? DefaultScanPorts : scan),
            Ports.Parse(string.IsNullOrWhiteSpace(vnc) ? DefaultVncPorts : vnc),
            Ports.Parse(string.IsNullOrWhiteSpace(http) ? DefaultHttpPorts : http));
    }

    public async Task<WebInfo?> GetWebInfoAsync(int ipId)
    {
        var row = await _db.DeviceIpAddresses.AsNoTracking().Include(i => i.Device).FirstOrDefaultAsync(i => i.Id == ipId);
        if (row == null || row.Device.IsDeleted) return null;
        var ports = await GetPortListsAsync();
        var open = ParseOpenPorts(row.OpenPorts);
        var httpPort = open.FirstOrDefault(p => ports.Http.Contains(p));
        if (httpPort == 0) return null;
        var scheme = httpPort is 443 or 8443 ? "https" : "http";
        return new WebInfo(row.Id, row.DeviceId, $"{scheme}://{row.IpAddress}:{httpPort}");
    }

    private static int[] ParseOpenPorts(string? openPorts) =>
        string.IsNullOrEmpty(openPorts)
            ? Array.Empty<int>()
            : openPorts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();

    private IpDto MapIp(DeviceIpAddress i, PortLists ports)
    {
        var open = ParseOpenPorts(i.OpenPorts);
        var vncPort = open.FirstOrDefault(p => ports.Vnc.Contains(p));
        var httpPort = open.FirstOrDefault(p => ports.Http.Contains(p));
        string? httpUrl = httpPort == 0 ? null : $"{(httpPort is 443 or 8443 ? "https" : "http")}://{i.IpAddress}:{httpPort}";
        return new IpDto(
            i.Id, i.IpAddress, i.SubnetId, i.Subnet?.Network, i.Source, i.AddedAt, i.LastSeenAt,
            IsOnline(i.LastSeenAt),
            vncPort == 0 ? null : vncPort,
            httpUrl,
            string.IsNullOrEmpty(i.OpenPorts) ? null : i.OpenPorts,
            i.Thumbnail != null);
    }

    private DeviceDto Map(Device d, PortLists ports) => new(
        d.Id,
        d.Mac,
        _oui.VendorForMac(d.Mac),
        d.Name,
        d.VncPassword,
        d.IsHidden,
        d.IsDeleted,
        d.CreatedAt,
        d.DeletedAt,
        d.LastSeenAt,
        d.IpAddresses.Any(i => IsOnline(i.LastSeenAt)),
        d.IpAddresses.OrderBy(i => IpNet.ToUint(i.IpAddress)).Select(i => MapIp(i, ports)).ToList());

    private static bool IsUnnamed(DeviceDto d) => string.IsNullOrWhiteSpace(d.Name);

    private async Task<List<Device>> LoadDevices(bool includeDeleted) =>
        await _db.Devices
            .AsNoTracking()
            .Include(d => d.IpAddresses).ThenInclude(i => i.Subnet)
            .Where(d => includeDeleted || !d.IsDeleted)
            .ToListAsync();

    /// <summary>The IPs that answered ping in the last scan (persisted by the discovery loop).</summary>
    public async Task<HashSet<string>> GetLastOnlineAsync()
    {
        var v = await GetSettingAsync(DiscoveryCoordinator.LastOnlineKey);
        if (string.IsNullOrEmpty(v)) return new HashSet<string>();
        try
        {
            return new HashSet<string>(System.Text.Json.JsonSerializer.Deserialize<List<string>>(v) ?? new List<string>());
        }
        catch
        {
            return new HashSet<string>();
        }
    }

    /// <summary>Unclaimed online IPs the user chose to hide (JSON array in AppSettings).</summary>
    public const string HiddenUnclaimedKey = "hidden_unclaimed_ips";

    public async Task<HashSet<string>> GetHiddenUnclaimedAsync()
    {
        var v = await GetSettingAsync(HiddenUnclaimedKey);
        if (string.IsNullOrEmpty(v)) return new HashSet<string>();
        try
        {
            return new HashSet<string>(System.Text.Json.JsonSerializer.Deserialize<List<string>>(v) ?? new List<string>());
        }
        catch
        {
            return new HashSet<string>();
        }
    }

    public async Task SetUnclaimedHiddenAsync(string ip, bool hidden)
    {
        var set = await GetHiddenUnclaimedAsync();
        if (hidden) set.Add(ip); else set.Remove(ip);
        await SetSettingAsync(HiddenUnclaimedKey,
            System.Text.Json.JsonSerializer.Serialize(set.OrderBy(IpNet.ToUint).ToList()));
    }

    /// <summary>Online IPs inside a subnet that no active device owns (hidden ones excluded).</summary>
    private async Task<List<string>> GetUnclaimedAsync(List<Subnet> subnets, int? onlySubnetId, HashSet<string> ownedIps)
    {
        var online = await GetLastOnlineAsync();
        var hidden = await GetHiddenUnclaimedAsync();
        return online
            .Where(ip => subnets.Any(s => (onlySubnetId == null || s.Id == onlySubnetId) && IpNet.Contains(s.Network, ip)))
            .Where(ip => !ownedIps.Contains(ip))
            .Where(ip => !hidden.Contains(ip))
            .OrderBy(IpNet.ToUint)
            .ToList();
    }

    public async Task<DashboardModel> GetDashboardAsync()
    {
        var devices = await LoadDevices(includeDeleted: false);
        var subnets = await _db.Subnets.AsNoTracking().ToListAsync();
        var ports = await GetPortListsAsync();
        var dtos = devices.Select(d => Map(d, ports)).ToList();

        var unnamed = dtos
            .Where(d => IsUnnamed(d) && !d.IsHidden && d.IpAddresses.Count > 0)
            .OrderByDescending(d => d.LastSeenAt)
            .ToList();

        var ownedIps = new HashSet<string>(devices.SelectMany(d => d.IpAddresses).Select(i => i.IpAddress));
        var unclaimed = await GetUnclaimedAsync(subnets, null, ownedIps);
        var hiddenUnclaimed = (await GetHiddenUnclaimedAsync())
            .Where(ip => subnets.Any(s => IpNet.Contains(s.Network, ip)))
            .OrderBy(IpNet.ToUint)
            .ToList();

        var stats = new List<SubnetStatDto>();
        foreach (var s in subnets)
        {
            var devIds = devices.SelectMany(d => d.IpAddresses)
                .Where(i => i.SubnetId == s.Id)
                .Select(i => i.DeviceId)
                .Distinct()
                .ToList();
            var devDtos = dtos.Where(d => devIds.Contains(d.Id)).ToList();
            var unclaimedCount = unclaimed.Count(ip => IpNet.Contains(s.Network, ip));
            stats.Add(new SubnetStatDto(s.Id, s.Name, s.Network, devDtos.Count, devDtos.Count(d => d.Online), devDtos.Count(IsUnnamed), unclaimedCount));
        }

        var list = dtos.Where(d => !d.IsHidden).OrderBy(d => d.Name ?? d.Mac).ToList();
        return new DashboardModel(unnamed, unclaimed, hiddenUnclaimed, stats, list);
    }

    public async Task<SubnetModel?> GetSubnetAsync(int subnetId)
    {
        var subnet = await _db.Subnets.AsNoTracking().FirstOrDefaultAsync(s => s.Id == subnetId);
        if (subnet == null) return null;

        var devices = (await LoadDevices(includeDeleted: false))
            .Where(d => d.IpAddresses.Any(i => i.SubnetId == subnetId))
            .ToList();
        var ports = await GetPortListsAsync();
        var dtos = devices.Select(d => Map(d, ports)).ToList();

        var unnamed = dtos.Where(d => IsUnnamed(d) && !d.IsHidden).OrderByDescending(d => d.LastSeenAt).ToList();
        var online = dtos.Where(d => !IsUnnamed(d) && !d.IsHidden && d.Online).OrderBy(d => d.Name).ToList();
        var offline = dtos.Where(d => !IsUnnamed(d) && !d.IsHidden && !d.Online).OrderBy(d => d.Name).ToList();
        var hidden = dtos.Where(d => d.IsHidden).OrderBy(d => d.Name ?? d.Mac).ToList();

        var allDevices = await LoadDevices(includeDeleted: false);
        var ownedIps = new HashSet<string>(allDevices.SelectMany(d => d.IpAddresses).Select(i => i.IpAddress));
        var unclaimed = await GetUnclaimedAsync(new List<Subnet> { subnet }, subnet.Id, ownedIps);
        var hiddenUnclaimed = (await GetHiddenUnclaimedAsync())
            .Where(ip => IpNet.Contains(subnet.Network, ip))
            .OrderBy(IpNet.ToUint)
            .ToList();

        var stat = new SubnetStatDto(subnet.Id, subnet.Name, subnet.Network, dtos.Count, online.Count, unnamed.Count, unclaimed.Count);
        return new SubnetModel(stat, unnamed, unclaimed, hiddenUnclaimed, online, offline, hidden);
    }

    public async Task<DeviceDto?> GetDeviceAsync(int id)
    {
        var d = await _db.Devices
            .AsNoTracking()
            .Include(x => x.IpAddresses).ThenInclude(i => i.Subnet)
            .FirstOrDefaultAsync(x => x.Id == id);
        if (d == null) return null;
        return Map(d, await GetPortListsAsync());
    }

    public async Task<List<DeviceDto>> GetRecycleBinAsync()
    {
        var devices = await LoadDevices(includeDeleted: true);
        var ports = await GetPortListsAsync();
        return devices.Where(d => d.IsDeleted).Select(d => Map(d, ports)).OrderByDescending(d => d.DeletedAt).ToList();
    }

    public async Task<List<Subnet>> GetSubnetsAsync() =>
        (await _db.Subnets.AsNoTracking().ToListAsync()).OrderBy(s => IpNet.ToUint(s.Network)).ToList();

    /// <summary>Creates a device manually (MAC is the identity and must be unique, also vs. recycle bin).</summary>
    public async Task<DeviceDto> CreateDeviceAsync(string mac, string? name, string? ip)
    {
        mac = IpNet.NormalizeMac(mac); // throws on invalid MAC
        if (await _db.Devices.AnyAsync(d => d.Mac == mac))
            throw new InvalidOperationException(
                $"A device with MAC {mac} already exists (possibly in the recycle bin — restore or purge it there first).");

        var device = new Device
        {
            Mac = mac,
            Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
            CreatedAt = DateTime.UtcNow
        };
        _db.Devices.Add(device);
        await _db.SaveChangesAsync();

        if (!string.IsNullOrWhiteSpace(ip))
            await AddIpAsync(device.Id, ip);

        return (await GetDeviceAsync(device.Id))!;
    }

    public async Task RenameAsync(int deviceId, string? name)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && !d.IsDeleted)
            ?? throw new InvalidOperationException("Device not found.");
        device.Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        await _db.SaveChangesAsync();
    }

    public async Task<IpDto> AddIpAsync(int deviceId, string ip, int? subnetId = null)
    {
        ip = ip.Trim();
        if (!IpNet.IsValidIp(ip))
            throw new InvalidOperationException($"'{ip}' is not a valid IPv4 address.");

        var device = await _db.Devices.Include(d => d.IpAddresses).FirstOrDefaultAsync(d => d.Id == deviceId && !d.IsDeleted)
            ?? throw new InvalidOperationException("Device not found.");
        if (device.IpAddresses.Any(i => i.IpAddress == ip))
            throw new InvalidOperationException($"This device already has IP {ip}.");

        var conflict = await _db.DeviceIpAddresses.Include(i => i.Device)
            .FirstOrDefaultAsync(i => i.IpAddress == ip && !i.OwnerDeleted && i.DeviceId != deviceId);
        if (conflict != null)
            throw new IpConflictException($"IP {ip} is already assigned to {Describe(conflict.Device)}.");

        if (subnetId == null)
            subnetId = (await _db.Subnets.AsNoTracking().ToListAsync())
                .FirstOrDefault(s => IpNet.Contains(s.Network, ip))?.Id;

        var row = new DeviceIpAddress
        {
            DeviceId = device.Id,
            IpAddress = ip,
            SubnetId = subnetId,
            Source = IpSource.Manual,
            AddedAt = DateTime.UtcNow
        };
        _db.DeviceIpAddresses.Add(row);
        await _db.SaveChangesAsync();
        await _db.Entry(row).Reference(i => i.Subnet).LoadAsync();
        return MapIp(row, await GetPortListsAsync());
    }

    public async Task RemoveIpAsync(int deviceId, int ipId)
    {
        var row = await _db.DeviceIpAddresses.FirstOrDefaultAsync(i => i.Id == ipId && i.DeviceId == deviceId)
            ?? throw new InvalidOperationException("IP address not found on this device.");
        _db.DeviceIpAddresses.Remove(row);
        await _db.SaveChangesAsync();
    }

    public async Task SetHiddenAsync(int deviceId, bool hidden)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && !d.IsDeleted)
            ?? throw new InvalidOperationException("Device not found.");
        device.IsHidden = hidden;
        await _db.SaveChangesAsync();
    }

    /// <summary>Moves a device to the recycle bin. Only allowed while the device is offline.</summary>
    public async Task DeleteAsync(int deviceId)
    {
        var device = await _db.Devices.Include(d => d.IpAddresses).FirstOrDefaultAsync(d => d.Id == deviceId && !d.IsDeleted)
            ?? throw new InvalidOperationException("Device not found.");
        if (device.IpAddresses.Any(i => IsOnline(i.LastSeenAt)))
            throw new InvalidOperationException("Device is currently online. Only offline devices can be removed.");
        device.IsDeleted = true;
        device.DeletedAt = DateTime.UtcNow;
        foreach (var ip in device.IpAddresses)
            ip.OwnerDeleted = true;
        await _db.SaveChangesAsync();
    }

    public async Task RestoreAsync(int deviceId)
    {
        var device = await _db.Devices.Include(d => d.IpAddresses).FirstOrDefaultAsync(d => d.Id == deviceId && d.IsDeleted)
            ?? throw new InvalidOperationException("Device not found in recycle bin.");
        foreach (var ip in device.IpAddresses)
        {
            var conflict = await _db.DeviceIpAddresses.Include(i => i.Device)
                .FirstOrDefaultAsync(i => i.IpAddress == ip.IpAddress && !i.OwnerDeleted && i.DeviceId != device.Id);
            if (conflict != null)
                throw new IpConflictException(
                    $"IP {ip.IpAddress} is now assigned to {Describe(conflict.Device)}. Remove it there before restoring this device.");
        }
        device.IsDeleted = false;
        device.DeletedAt = null;
        foreach (var ip in device.IpAddresses)
            ip.OwnerDeleted = false;
        await _db.SaveChangesAsync();
    }

    /// <summary>Permanently deletes a device from the recycle bin.</summary>
    public async Task PurgeAsync(int deviceId)
    {
        var device = await _db.Devices.Include(d => d.IpAddresses).FirstOrDefaultAsync(d => d.Id == deviceId && d.IsDeleted)
            ?? throw new InvalidOperationException("Device not found in recycle bin.");
        _db.DeviceIpAddresses.RemoveRange(device.IpAddresses);
        _db.Devices.Remove(device);
        await _db.SaveChangesAsync();
    }

    public async Task<Subnet> AddSubnetAsync(string name, string network)
    {
        name = name.Trim();
        network = network.Trim();
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("Subnet name is required.");
        var (net, _, _) = IpNet.ParseCidr(network); // throws on invalid CIDR
        network = $"{IpNet.ToString(net)}/{network.Split('/')[1]}";

        if (await _db.Subnets.AnyAsync(s => s.Network == network))
            throw new InvalidOperationException($"Subnet {network} already exists.");

        var subnet = new Subnet { Name = name, Network = network, CreatedAt = DateTime.UtcNow };
        _db.Subnets.Add(subnet);
        await _db.SaveChangesAsync();
        return subnet;
    }

    public async Task<string?> GetSettingAsync(string key) =>
        (await _db.AppSettings.AsNoTracking().FirstOrDefaultAsync(a => a.Key == key))?.Value;

    public async Task SetSettingAsync(string key, string? value)
    {
        var setting = await _db.AppSettings.FirstOrDefaultAsync(a => a.Key == key);
        if (setting == null)
        {
            setting = new AppSetting { Key = key, Value = value ?? "" };
            _db.AppSettings.Add(setting);
        }
        else
        {
            setting.Value = value ?? "";
        }
        await _db.SaveChangesAsync();
    }

    public async Task SetVncPasswordAsync(int deviceId, string? password)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && !d.IsDeleted)
            ?? throw new InvalidOperationException("Device not found.");
        device.VncPassword = string.IsNullOrEmpty(password) ? null : password;
        await _db.SaveChangesAsync();
    }

    /// <summary>Info needed by the noVNC console page (device-specific password wins over the configured default).</summary>
    public async Task<VncConsoleInfo?> GetVncConsoleInfoAsync(int ipId)
    {
        var row = await _db.DeviceIpAddresses.AsNoTracking().Include(i => i.Device).FirstOrDefaultAsync(i => i.Id == ipId);
        if (row == null || row.Device.IsDeleted) return null;
        var fallback = await GetSettingAsync(DefaultVncPasswordKey);
        return new VncConsoleInfo(row.Id, row.DeviceId, row.IpAddress, row.VncPort ?? 5900, row.Device.VncPassword ?? fallback);
    }

    /// <summary>Captures a fresh VNC thumbnail for one IP right now. Returns false if there is no VNC server or capture failed.</summary>
    public async Task<bool> RefreshThumbnailAsync(int ipId)
    {
        var row = await _db.DeviceIpAddresses.Include(i => i.Device).FirstOrDefaultAsync(i => i.Id == ipId);
        if (row == null || row.Device.IsDeleted || row.VncPort == null) return false;
        var fallback = await GetSettingAsync(DefaultVncPasswordKey);
        var png = await _vnc.CaptureAsync(row.IpAddress, row.VncPort.Value, row.Device.VncPassword ?? fallback, 8000, CancellationToken.None);
        if (png == null) return false;
        row.Thumbnail = png;
        row.ThumbnailAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return true;
    }

    /// <summary>Removes a subnet. Device IPs are kept (they just lose their subnet association).</summary>
    public async Task RemoveSubnetAsync(int subnetId)
    {
        var subnet = await _db.Subnets.FirstOrDefaultAsync(s => s.Id == subnetId)
            ?? throw new InvalidOperationException("Subnet not found.");
        await _db.DeviceIpAddresses
            .Where(i => i.SubnetId == subnetId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.SubnetId, (int?)null));
        _db.Subnets.Remove(subnet);
        await _db.SaveChangesAsync();
    }
}
