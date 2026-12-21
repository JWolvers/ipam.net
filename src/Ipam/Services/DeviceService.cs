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
    private readonly PeerSyncService _peer;

    public DeviceService(IpamDbContext db, IpamSettings settings, OuiLookupService oui, VncScreenshotService vnc, PeerSyncService peer)
    {
        _db = db;
        _settings = settings;
        _oui = oui;
        _vnc = vnc;
        _peer = peer;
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

    /// <summary>The configured name of this site (used for the local site's pill).</summary>
    private string LocalSiteName() =>
        string.IsNullOrWhiteSpace(_settings.SiteName) ? "Local" : _settings.SiteName;

    /// <summary>All sites a device has entries at — the local site name for local IPs, plus each remote site name. Always at least one pill.</summary>
    public List<string> ComputeSiteNames(DeviceDto d)
    {
        var sites = new List<string>();
        if (d.IpAddresses.Any(i => i.SiteBaseUrl == "") || d.SiteName == null)
            sites.Add(LocalSiteName());
        foreach (var name in d.IpAddresses.Select(i => i.SiteName).Where(n => n != null).Distinct())
            if (!sites.Contains(name!)) sites.Add(name!);
        if (d.SiteName != null && !sites.Contains(d.SiteName)) sites.Add(d.SiteName);
        return sites;
    }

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
            stats.Add(new SubnetStatDto(s.Id, s.Name, s.Network, devDtos.Count, devDtos.Count(d => d.Online), devDtos.Count(IsUnnamed), unclaimedCount, IpNet.SubnetKey(s.Network), new List<string> { LocalSiteName() }));
        }

        var list = dtos.Where(d => !d.IsHidden).OrderBy(d => d.Name ?? d.Mac).ToList();
        return new DashboardModel(unnamed, unclaimed, stats, list);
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

        var stat = new SubnetStatDto(subnet.Id, subnet.Name, subnet.Network, dtos.Count, online.Count, unnamed.Count, unclaimed.Count, IpNet.SubnetKey(subnet.Network), new List<string> { LocalSiteName() });
        return new SubnetModel(stat, unnamed, unclaimed, hiddenUnclaimed, online, offline, hidden, subnet.Id);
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
        await _peer.FanOutDeviceUpdateAsync(device.Mac, device.Name, null, null);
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
            throw new IpConflictException($"IP {ip} is already assigned to {Describe(conflict.Device)} on this site.");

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
        await _peer.FanOutIpAddAsync(device.Mac, ip);
        return MapIp(row, await GetPortListsAsync());
    }

    public async Task RemoveIpAsync(int deviceId, int ipId)
    {
        var row = await _db.DeviceIpAddresses.FirstOrDefaultAsync(i => i.Id == ipId && i.DeviceId == deviceId)
            ?? throw new InvalidOperationException("IP address not found on this device.");
        _db.DeviceIpAddresses.Remove(row);
        await _db.SaveChangesAsync();
        await _peer.FanOutIpRemoveAsync(row.IpAddress);
    }

    public async Task SetHiddenAsync(int deviceId, bool hidden)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && !d.IsDeleted)
            ?? throw new InvalidOperationException("Device not found.");
        device.IsHidden = hidden;
        await _db.SaveChangesAsync();
        await _peer.FanOutDeviceUpdateAsync(device.Mac, null, hidden, null);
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
        await _peer.FanOutDeleteAsync(device.Mac);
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
            throw new InvalidOperationException($"Subnet {network} already exists on this site.");

        var subnet = new Subnet { Name = name, Network = network, CreatedAt = DateTime.UtcNow };
        _db.Subnets.Add(subnet);
        await _db.SaveChangesAsync();
        return subnet;
    }

    public async Task<string?> GetSettingAsync(string key) =>
        (await _db.AppSettings.AsNoTracking().FirstOrDefaultAsync(a => a.Key == key))?.Value;

    /// <summary>
    /// Loads the DB-backed settings into the live runtime settings object and syncs the
    /// local Site row. Call after changing any of them (the Config page does this).
    /// </summary>
    public async Task ApplyDbSettingsAsync()
    {
        foreach (var key in new[]
        {
            IpamSettings.KAdminPassword, IpamSettings.KAdminSecret, IpamSettings.KPollInterval,
            IpamSettings.KOnlineWindow, IpamSettings.KSiteName, IpamSettings.KSiteUrl
        })
            _settings.Apply(key, await GetSettingAsync(key));
        var local = await _db.Sites.FirstOrDefaultAsync(s => s.IsLocal);
        if (local != null)
        {
            if (!string.IsNullOrWhiteSpace(_settings.SiteName)) local.Name = _settings.SiteName;
            if (!string.IsNullOrWhiteSpace(_settings.SiteUrl)) local.BaseUrl = PeerSyncService.NormalizeUrl(_settings.SiteUrl);
            await _db.SaveChangesAsync();
        }
    }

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
        await _peer.FanOutDeviceUpdateAsync(device.Mac, null, null, device.VncPassword);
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
            ?? throw new InvalidOperationException("Subnet not found (subnets of other sites are managed there).");
        await _db.DeviceIpAddresses
            .Where(i => i.SubnetId == subnetId)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.SubnetId, (int?)null));
        _db.Subnets.Remove(subnet);
        await _db.SaveChangesAsync();
    }

    // ================= multi-site: MAC-based edits (local apply + fan-out to peers) ==========

    public async Task RenameByMacAsync(string mac, string? name)
    {
        var dev = await _db.Devices.FirstOrDefaultAsync(d => d.Mac == mac && !d.IsDeleted);
        if (dev != null)
        {
            dev.Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
            await _db.SaveChangesAsync();
        }
        await _peer.FanOutDeviceUpdateAsync(mac, name, null, null);
    }

    public async Task SetHiddenByMacAsync(string mac, bool hidden)
    {
        var dev = await _db.Devices.FirstOrDefaultAsync(d => d.Mac == mac && !d.IsDeleted);
        if (dev != null)
        {
            dev.IsHidden = hidden;
            await _db.SaveChangesAsync();
        }
        await _peer.FanOutDeviceUpdateAsync(mac, null, hidden, null);
    }

    public async Task SetVncPasswordByMacAsync(string mac, string? password)
    {
        var dev = await _db.Devices.FirstOrDefaultAsync(d => d.Mac == mac && !d.IsDeleted);
        if (dev != null)
        {
            dev.VncPassword = string.IsNullOrWhiteSpace(password) ? null : password;
            await _db.SaveChangesAsync();
        }
        await _peer.FanOutDeviceUpdateAsync(mac, null, null, password);
    }

    public async Task DeleteByMacAsync(string mac)
    {
        var dev = await _db.Devices.Include(d => d.IpAddresses).FirstOrDefaultAsync(d => d.Mac == mac && !d.IsDeleted);
        if (dev != null)
        {
            if (dev.IpAddresses.Any(i => IsOnline(i.LastSeenAt)))
                throw new InvalidOperationException("Device is currently online. Only offline devices can be removed.");
            dev.IsDeleted = true;
            dev.DeletedAt = DateTime.UtcNow;
            foreach (var ip in dev.IpAddresses) ip.OwnerDeleted = true;
            await _db.SaveChangesAsync();
        }
        await _peer.FanOutDeleteAsync(mac);
    }

    public async Task AddIpByMacAsync(string mac, string ip)
    {
        var dev = await _db.Devices.FirstOrDefaultAsync(d => d.Mac == mac && !d.IsDeleted)
            ?? throw new InvalidOperationException("Device not found on this site (it may live on a peer site).");
        await AddIpAsync(dev.Id, ip);
        await _peer.FanOutIpAddAsync(mac, ip.Trim());
    }

    public async Task RemoveIpByMacAsync(string mac, string ip)
    {
        var dev = await _db.Devices.Include(d => d.IpAddresses).FirstOrDefaultAsync(d => d.Mac == mac && !d.IsDeleted);
        if (dev != null)
        {
            var row = dev.IpAddresses.FirstOrDefault(i => i.IpAddress == ip);
            if (row != null)
            {
                _db.DeviceIpAddresses.Remove(row);
                await _db.SaveChangesAsync();
            }
        }
        await _peer.FanOutIpRemoveAsync(ip);
    }

    /// <summary>Local device by MAC, or a merged view of the peer site's device.</summary>
    public async Task<DeviceDto?> GetDeviceByMacAsync(string mac)
    {
        var local = await _db.Devices.AsNoTracking().Include(d => d.IpAddresses).ThenInclude(i => i.Subnet)
            .FirstOrDefaultAsync(d => d.Mac == mac);
        if (local != null)
        {
            var dto = Map(local, await GetPortListsAsync());
            foreach (var (site, snap) in await _peer.FetchAllAsync())
            {
                var rd = snap?.Devices.FirstOrDefault(d => d.Mac == mac);
                if (rd != null && snap != null)
                    dto = dto with { IpAddresses = dto.IpAddresses.Concat(MapRemote(rd, snap, await GetPortListsAsync()).IpAddresses).ToList() };
            }
            return dto with { SiteNames = ComputeSiteNames(dto) };
        }
        foreach (var (site, snap) in await _peer.FetchAllAsync())
        {
            var rd = snap?.Devices.FirstOrDefault(d => d.Mac == mac);
            if (rd != null && snap != null)
                return MapRemote(rd, snap, await GetPortListsAsync());
        }
        return null;
    }

    private DeviceDto MapRemote(RemoteDeviceDto rd, PeerSnapshot snap, PortLists ports) =>
        new(0, rd.Mac, _oui.VendorForMac(rd.Mac), rd.Name, null, rd.IsHidden, false,
            DateTime.UtcNow, null, rd.LastSeenAt, rd.Ips.Any(i => i.Online),
            rd.Ips.Select(i =>
            {
                var open = string.IsNullOrEmpty(i.OpenPorts) ? Array.Empty<int>()
                    : i.OpenPorts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();
                var httpPort = open.FirstOrDefault(p => ports.Http.Contains(p));
                return new IpDto(i.Id, i.IpAddress, null, i.Network, Enum.Parse<IpSource>(i.Source),
                    DateTime.UtcNow, i.LastSeenAt, i.Online, i.VncPort,
                    httpPort == 0 ? null : $"{(httpPort is 443 or 8443 ? "https" : "http")}://{i.IpAddress}:{httpPort}",
                    i.OpenPorts, false, snap.SiteUrl, snap.SiteName);
            }).ToList(),
            snap.SiteName);

    /// <summary>All subnets of all sites merged by network (for the nav menu). No counts.</summary>
    public async Task<List<SubnetStatDto>> GetMergedSubnetListAsync()
    {
        var local = await _db.Subnets.AsNoTracking().ToListAsync();
        var peers = await _peer.FetchAllAsync();
        var byNetwork = new Dictionary<string, (List<string> Sites, int LocalId, string Name)>();
        foreach (var s in local)
            byNetwork[s.Network] = (new List<string> { LocalSiteName() }, s.Id, s.Name);
        foreach (var (site, snap) in peers)
        {
            if (snap == null) continue;
            foreach (var rs in snap.Subnets)
            {
                if (byNetwork.TryGetValue(rs.Network, out var e)) e.Sites.Add(snap.SiteName);
                else byNetwork[rs.Network] = (new List<string> { snap.SiteName }, 0, rs.Name);
            }
        }
        return byNetwork
            .OrderBy(kv => IpNet.ParseCidr(kv.Key).Network)
            .Select(kv => new SubnetStatDto(kv.Value.LocalId, kv.Value.Name, kv.Key, 0, 0, 0, 0, IpNet.SubnetKey(kv.Key), kv.Value.Sites))
            .ToList();
    }

    /// <summary>Dashboard with devices and subnet cards merged across all connected sites.</summary>
    public async Task<DashboardModel> GetMergedDashboardAsync()
    {
        var local = await GetDashboardAsync();
        var peers = await _peer.FetchAllAsync();
        var ports = await GetPortListsAsync();

        // merge devices by MAC: local row wins, remote IPs of the same MAC are merged in;
        // remote-only devices are added with their site
        var devices = new List<DeviceDto>(local.Devices);
        var byMac = devices.ToDictionary(d => d.Mac);
        foreach (var (site, snap) in peers)
        {
            if (snap == null) continue;
            foreach (var rd in snap.Devices)
            {
                if (byMac.TryGetValue(rd.Mac, out var existing))
                {
                    var remoteIps = MapRemote(rd, snap, ports).IpAddresses;
                    byMac[rd.Mac] = existing with
                    {
                        IpAddresses = existing.IpAddresses.Concat(remoteIps).ToList()
                    };
                }
                else
                {
                    var dto = MapRemote(rd, snap, ports);
                    byMac[rd.Mac] = dto;
                    devices.Add(dto);
                }
            }
        }
        devices = byMac.Values.Select(d => d with { SiteNames = ComputeSiteNames(d) }).ToList();

        // merged subnet cards: one card per unique network, labeled with all sites that have it
        var byNetwork = new Dictionary<string, (List<string> Sites, int LocalId, string Name)>();
        foreach (var s in local.SubnetStats)
            byNetwork[s.Network] = (new List<string> { LocalSiteName() }, s.Id, s.Name);
        foreach (var (site, snap) in peers)
        {
            if (snap == null) continue;
            foreach (var rs in snap.Subnets)
            {
                if (byNetwork.TryGetValue(rs.Network, out var e))
                    e.Sites.Add(snap.SiteName);
                else
                    byNetwork[rs.Network] = (new List<string> { snap.SiteName }, 0, rs.Name);
            }
        }
        var stats = new List<SubnetStatDto>();
        foreach (var (network, (sites, localId, name)) in byNetwork.OrderBy(kv => IpNet.ParseCidr(kv.Key).Network))
        {
            var devs = devices.Where(d => d.IpAddresses.Any(i => i.SubnetNetwork == network || IpNet.Contains(network, i.IpAddress))).ToList();
            var unclaimed = local.UnclaimedIps.Count(ip => IpNet.Contains(network, ip));
            stats.Add(new SubnetStatDto(localId, name, network, devs.Count, devs.Count(d => d.Online),
                devs.Count(IsUnnamed), unclaimed, IpNet.SubnetKey(network), sites));
        }

        return new DashboardModel(local.UnnamedDevices, local.UnclaimedIps, stats, devices.OrderBy(d => d.Name ?? d.Mac).ToList());
    }

    /// <summary>Subnet page merged across all sites that have this network (overlapping subnets combine).</summary>
    public async Task<SubnetModel?> GetMergedSubnetAsync(string network)
    {
        (uint net, _, _) = IpNet.ParseCidr(network);
        network = $"{IpNet.ToString(net)}/{network.Split('/')[1]}";

        var localSubnet = await _db.Subnets.AsNoTracking().FirstOrDefaultAsync(s => s.Network == network);
        var peers = await _peer.FetchAllAsync();
        var ports = await GetPortListsAsync();

        var sites = new List<string> { LocalSiteName() };
        var name = localSubnet?.Name ?? network;
        var remoteSubnets = new List<(string SiteName, RemoteSubnetDto Sub)>();
        foreach (var (site, snap) in peers)
        {
            if (snap == null) continue;
            foreach (var rs in snap.Subnets.Where(s => s.Network == network))
            {
                sites.Add(snap.SiteName);
                remoteSubnets.Add((snap.SiteName, rs));
            }
        }

        // merged devices: local devices with an IP in this network + remote devices with an IP in it
        var localDevices = (await LoadDevices(includeDeleted: false))
            .Where(d => d.IpAddresses.Any(i => i.SubnetId == localSubnet?.Id || (localSubnet == null && IpNet.Contains(network, i.IpAddress))))
            .ToList();
        var dtos = localDevices.Select(d => Map(d, ports)).ToList();
        var byMac = dtos.ToDictionary(d => d.Mac);
        foreach (var (site, snap) in peers)
        {
            if (snap == null) continue;
            foreach (var rd in snap.Devices.Where(d => d.Ips.Any(i => i.Network == network)))
            {
                if (byMac.TryGetValue(rd.Mac, out var existing))
                {
                    var remoteIps = MapRemote(rd, snap, ports).IpAddresses
                        .Where(i => i.SubnetNetwork == network);
                    byMac[rd.Mac] = existing with
                    {
                        IpAddresses = existing.IpAddresses.Concat(remoteIps).ToList()
                    };
                }
                else
                {
                    var dto = MapRemote(rd, snap, ports);
                    byMac[rd.Mac] = dto;
                    dtos.Add(dto);
                }
            }
        }
        dtos = byMac.Values.Select(d => d with { SiteNames = ComputeSiteNames(d) }).ToList();

        var unnamed = dtos.Where(d => IsUnnamed(d) && !d.IsHidden).OrderByDescending(d => d.LastSeenAt).ToList();
        var online = dtos.Where(d => !IsUnnamed(d) && !d.IsHidden && d.Online).OrderBy(d => d.Name).ToList();
        var offline = dtos.Where(d => !IsUnnamed(d) && !d.IsHidden && !d.Online).OrderBy(d => d.Name).ToList();
        var hidden = dtos.Where(d => d.IsHidden).OrderBy(d => d.Name ?? d.Mac).ToList();

        var allDevices = await LoadDevices(includeDeleted: false);
        var ownedIps = new HashSet<string>(allDevices.SelectMany(d => d.IpAddresses).Select(i => i.IpAddress));
        var subnets = localSubnet != null ? new List<Subnet> { localSubnet } : new List<Subnet>();
        var unclaimed = await GetUnclaimedAsync(subnets, localSubnet?.Id, ownedIps);
        var hiddenUnclaimed = (await GetHiddenUnclaimedAsync()).Where(ip => IpNet.Contains(network, ip)).OrderBy(IpNet.ToUint).ToList();

        var stat = new SubnetStatDto(localSubnet?.Id ?? 0, name, network, dtos.Count, online.Count, unnamed.Count, unclaimed.Count, IpNet.SubnetKey(network), sites);
        return new SubnetModel(stat, unnamed, unclaimed, hiddenUnclaimed, online, offline, hidden, localSubnet?.Id);
    }
}
