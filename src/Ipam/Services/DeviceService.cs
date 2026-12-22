using Ipam.Data;
using Microsoft.EntityFrameworkCore;

namespace Ipam.Services;

/// <summary>Where to reach a device's console/terminal. Contains no credentials — those are entered in the browser.</summary>
public record ConsoleTarget(int IpId, string IpAddress, int Port, int DeviceId, string DeviceMac);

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
    private readonly PeerSyncService _peer;
    private readonly ChangeNotifier _notifier;

    public DeviceService(IpamDbContext db, IpamSettings settings, OuiLookupService oui, PeerSyncService peer, ChangeNotifier notifier)
    {
        _db = db;
        _settings = settings;
        _oui = oui;
        _peer = peer;
        _notifier = notifier;
    }

    /// <summary>Raises the change event so open pages re-render immediately.</summary>
    private void Touch() => _notifier.Notify();

    private bool IsOnline(DateTime? lastSeen) =>
        lastSeen.HasValue && DateTime.UtcNow - lastSeen.Value <= TimeSpan.FromSeconds(_settings.OnlineWindowSeconds);

    private static string Describe(Device d) =>
        string.IsNullOrWhiteSpace(d.Name) ? $"unnamed device {d.Mac}" : $"{d.Name} ({d.Mac})";

    public const string ScanPortsKey = "scan_ports";
    public const string VncPortsKey = "vnc_ports";
    public const string SshPortsKey = "ssh_ports";
    public const string HttpPortsKey = "http_ports";
    public const string DefaultScanPorts = "22,80,443,445,3389,5900-5905,8000,8080,8081,8443,8888";
    public const string DefaultVncPorts = "5900-5905";
    public const string DefaultSshPorts = "22";
    public const string DefaultHttpPorts = "80,443,8000,8080,8081,8443,8888";

    public async Task<PortLists> GetPortListsAsync()
    {
        var scan = await GetSettingAsync(ScanPortsKey);
        var vnc = await GetSettingAsync(VncPortsKey);
        var ssh = await GetSettingAsync(SshPortsKey);
        var http = await GetSettingAsync(HttpPortsKey);
        return new PortLists(
            Ports.Parse(string.IsNullOrWhiteSpace(scan) ? DefaultScanPorts : scan),
            Ports.Parse(string.IsNullOrWhiteSpace(vnc) ? DefaultVncPorts : vnc),
            Ports.Parse(string.IsNullOrWhiteSpace(ssh) ? DefaultSshPorts : ssh),
            Ports.Parse(string.IsNullOrWhiteSpace(http) ? DefaultHttpPorts : http));
    }

    private static int[] ParseOpenPorts(string? openPorts) =>
        string.IsNullOrEmpty(openPorts)
            ? Array.Empty<int>()
            : openPorts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();

    private IpDto MapIp(DeviceIpAddress i, PortLists ports, string? mac = null)
    {
        var open = ParseOpenPorts(i.OpenPorts);
        var vncPort = open.FirstOrDefault(p => ports.Vnc.Contains(p));
        var sshPort = open.FirstOrDefault(p => ports.Ssh.Contains(p));
        var httpPort = open.FirstOrDefault(p => ports.Http.Contains(p));
        string? httpUrl = httpPort == 0 ? null : $"{(httpPort is 443 or 8443 ? "https" : "http")}://{i.IpAddress}:{httpPort}";
        return new IpDto(
            i.Id, i.IpAddress, i.SubnetId, i.Subnet?.Network, i.Source, i.AddedAt, i.LastSeenAt,
            IsOnline(i.LastSeenAt),
            httpUrl,
            string.IsNullOrEmpty(i.OpenPorts) ? null : i.OpenPorts,
            "", null, mac,
            vncPort == 0 ? null : vncPort,
            sshPort == 0 ? null : sshPort,
            i.Hostname);
    }

    /// <summary>Groups MAC rows into logical devices: rows sharing a GroupKey are one device; ungrouped rows stand alone.</summary>
    private static List<List<Device>> GroupRows(List<Device> rows) =>
        rows.GroupBy(d => d.GroupKey ?? ("mac:" + d.Mac))
            .Select(g => g.OrderBy(d => d.Id).ToList())
            .ToList();

    /// <summary>Maps one logical device (a MAC row or a merged group of rows) to a DTO. IPs keep their owning MAC.</summary>
    private DeviceDto MapGroup(List<Device> members, PortLists ports)
    {
        var first = members.OrderBy(m => m.Id).First();
        var name = members.Select(m => m.Name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
        var ips = members.SelectMany(m => m.IpAddresses.Select(i => MapIp(i, ports, m.Mac)))
            .OrderBy(i => IpNet.ToUint(i.IpAddress))
            .ToList();
        return new DeviceDto(
            first.Id,
            first.Mac,
            _oui.VendorForMac(first.Mac),
            name,
            members.Any(m => m.IsHidden),
            members.Any(m => m.IsDeleted),
            members.Min(m => m.CreatedAt),
            members.Where(m => m.IsDeleted).Select(m => m.DeletedAt).OrderByDescending(x => x).FirstOrDefault(),
            members.Select(m => m.LastSeenAt).Where(v => v.HasValue).OrderByDescending(v => v).FirstOrDefault(),
            ips.Any(i => i.Online),
            ips,
            null,
            null,
            members.Select(m => m.Mac).ToList());
    }

    private DeviceDto Map(Device d, PortLists ports) => MapGroup(new List<Device> { d }, ports);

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

    /// <summary>All MAC rows of the logical device that contains this MAC (or just the row when ungrouped).</summary>
    private async Task<List<Device>> GetGroupByMacAsync(string mac)
    {
        var row = await _db.Devices.FirstOrDefaultAsync(d => d.Mac == mac);
        if (row == null) return new List<Device>();
        if (row.GroupKey == null) return new List<Device> { row };
        return await _db.Devices.Where(d => d.GroupKey == row.GroupKey).ToListAsync();
    }

    /// <summary>All MAC rows of the logical device that contains this row id.</summary>
    private async Task<List<Device>> GetGroupByIdAsync(int id)
    {
        var row = await _db.Devices.FirstOrDefaultAsync(d => d.Id == id);
        if (row == null) return new List<Device>();
        if (row.GroupKey == null) return new List<Device> { row };
        return await _db.Devices.Where(d => d.GroupKey == row.GroupKey).ToListAsync();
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

    /// <summary>Hides/shows an unclaimed online IP locally and on all connected peer sites.</summary>
    public async Task SetUnclaimedHiddenAsync(string ip, bool hidden)
    {
        await SetUnclaimedHiddenLocalAsync(ip, hidden);
        await _peer.FanOutUnclaimedHideAsync(ip, hidden);
        Touch();
    }

    /// <summary>Local-only variant (used by the peer API so the fan-out is not sent back).</summary>
    public async Task SetUnclaimedHiddenLocalAsync(string ip, bool hidden)
    {
        var set = await GetHiddenUnclaimedAsync();
        if (hidden) set.Add(ip); else set.Remove(ip);
        await SetSettingAsync(HiddenUnclaimedKey,
            System.Text.Json.JsonSerializer.Serialize(set.OrderBy(IpNet.ToUint).ToList()));
    }

    /// <summary>Online IPs inside a subnet that no active device owns (hidden ones excluded).</summary>
    private async Task<List<UnclaimedIpDto>> GetUnclaimedAsync(List<Subnet> subnets, int? onlySubnetId, HashSet<string> ownedIps)
    {
        var online = await GetLastOnlineAsync();
        var hidden = await GetHiddenUnclaimedAsync();
        var hosts = await GetLastHostnamesAsync();
        return online
            .Where(ip => subnets.Any(s => (onlySubnetId == null || s.Id == onlySubnetId) && IpNet.Contains(s.Network, ip)))
            .Where(ip => !ownedIps.Contains(ip))
            .Where(ip => !hidden.Contains(ip))
            .OrderBy(IpNet.ToUint)
            .Select(ip => new UnclaimedIpDto(ip, "", null, hosts.TryGetValue(ip, out var h) ? h : null))
            .ToList();
    }

    private async Task<Dictionary<string, string>> GetLastHostnamesAsync()
    {
        var v = await GetSettingAsync(DiscoveryCoordinator.LastHostnamesKey);
        if (string.IsNullOrWhiteSpace(v)) return new();
        try { return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(v) ?? new(); }
        catch { return new(); }
    }

    public async Task<DashboardModel> GetDashboardAsync()
    {
        var devices = await LoadDevices(includeDeleted: false);
        var subnets = await _db.Subnets.AsNoTracking().ToListAsync();
        var ports = await GetPortListsAsync();
        var groups = GroupRows(devices);
        var dtos = new List<DeviceDto>();
        var dtoByMember = new Dictionary<int, DeviceDto>();
        foreach (var g in groups)
        {
            var dto = MapGroup(g, ports);
            dtos.Add(dto);
            foreach (var m in g) dtoByMember[m.Id] = dto;
        }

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
            var devDtos = devIds.Select(id => dtoByMember[id]).Distinct().ToList();
            var unclaimedCount = unclaimed.Count(u => IpNet.Contains(s.Network, u.Ip));
            stats.Add(new SubnetStatDto(s.Id, s.Name, s.Network, devDtos.Count, devDtos.Count(d => d.Online), devDtos.Count(IsUnnamed), unclaimedCount, IpNet.SubnetKey(s.Network), new List<string> { LocalSiteName() }));
        }

        var list = dtos.Where(d => !d.IsHidden).OrderBy(d => d.Name ?? d.Mac).ToList();
        var hidden = dtos.Where(d => d.IsHidden).OrderBy(d => d.Name ?? d.Mac).ToList();
        return new DashboardModel(unnamed, unclaimed, stats, list, hidden);
    }

    public async Task<SubnetModel?> GetSubnetAsync(int subnetId)
    {
        var subnet = await _db.Subnets.AsNoTracking().FirstOrDefaultAsync(s => s.Id == subnetId);
        if (subnet == null) return null;

        var ports = await GetPortListsAsync();
        var devices = GroupRows(await LoadDevices(includeDeleted: false))
            .Where(g => g.Any(m => m.IpAddresses.Any(i => i.SubnetId == subnetId)))
            .ToList();
        var dtos = devices.Select(g => MapGroup(g, ports)).ToList();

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
        var d = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (d == null) return null;
        var members = d.GroupKey == null
            ? await _db.Devices.AsNoTracking().Include(x => x.IpAddresses).ThenInclude(i => i.Subnet)
                .Where(x => x.Id == id).ToListAsync()
            : await _db.Devices.AsNoTracking().Include(x => x.IpAddresses).ThenInclude(i => i.Subnet)
                .Where(x => x.GroupKey == d.GroupKey).ToListAsync();
        return MapGroup(members, await GetPortListsAsync());
    }

    public async Task<List<DeviceDto>> GetRecycleBinAsync()
    {
        var devices = await LoadDevices(includeDeleted: true);
        var ports = await GetPortListsAsync();
        return GroupRows(devices)
            .Where(g => g.Any(d => d.IsDeleted))
            .Select(g => MapGroup(g, ports))
            .OrderByDescending(d => d.DeletedAt)
            .ToList();
    }

    public async Task<List<Subnet>> GetSubnetsAsync() =>
        (await _db.Subnets.AsNoTracking().ToListAsync())
            .OrderBy(s => IpNet.ParseCidr(s.Network).Network).ToList(); // Network is a CIDR — parse before ToUint

    /// <summary>Creates a device manually (MAC is the identity and must be unique, also vs. recycle bin).</summary>
    public async Task<DeviceDto> CreateDeviceAsync(string? mac, string? name, string? ip)
    {
        // A device needs a name plus at least a MAC or an IP (all three is fine too).
        name = name?.Trim();
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("A device name is required (a device needs a name plus a MAC and/or an IP).");
        mac = string.IsNullOrWhiteSpace(mac) ? null : IpNet.NormalizeMac(mac); // throws on invalid MAC
        if (mac == null && string.IsNullOrWhiteSpace(ip))
            throw new InvalidOperationException("Provide a MAC or an IP address (or both).");

        string key;
        if (mac != null)
        {
            if (await _db.Devices.AnyAsync(d => d.Mac == mac))
                throw new InvalidOperationException(
                    $"A device with MAC {mac} already exists (possibly in the recycle bin — restore or purge it there first).");
            key = mac;
        }
        else
        {
            // MAC-less device: synthetic unique key ("~…") so all the by-MAC plumbing keeps working
            key = "~" + Guid.NewGuid().ToString("N")[..12];
        }

        var device = new Device
        {
            Mac = key,
            Name = name,
            CreatedAt = DateTime.UtcNow
        };
        _db.Devices.Add(device);
        await _db.SaveChangesAsync();

        if (!string.IsNullOrWhiteSpace(ip))
            await AddIpAsync(device.Id, ip.Trim());

        Touch();
        return (await GetDeviceAsync(device.Id))!;
    }

    public async Task RenameAsync(int deviceId, string? name)
    {
        var members = (await GetGroupByIdAsync(deviceId)).Where(d => !d.IsDeleted).ToList();
        if (members.Count == 0) throw new InvalidOperationException("Device not found.");
        foreach (var device in members)
        {
            device.Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
            await _peer.FanOutDeviceUpdateAsync(device.Mac, device.Name, null);
        }
        await _db.SaveChangesAsync();
        Touch();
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
        Touch();
        return MapIp(row, await GetPortListsAsync(), device.Mac);
    }

    public async Task RemoveIpAsync(int deviceId, int ipId)
    {
        var row = await _db.DeviceIpAddresses.FirstOrDefaultAsync(i => i.Id == ipId && i.DeviceId == deviceId)
            ?? throw new InvalidOperationException("IP address not found on this device.");
        _db.DeviceIpAddresses.Remove(row);
        await _db.SaveChangesAsync();
        await _peer.FanOutIpRemoveAsync(row.IpAddress);
        Touch();
    }

    public async Task SetHiddenAsync(int deviceId, bool hidden)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId && !d.IsDeleted)
            ?? throw new InvalidOperationException("Device not found.");
        device.IsHidden = hidden;
        await _db.SaveChangesAsync();
        await _peer.FanOutDeviceUpdateAsync(device.Mac, null, hidden);
        Touch();
    }

    /// <summary>Moves a device to the recycle bin. Only allowed while the device is offline.</summary>
    public async Task DeleteAsync(int deviceId)
    {
        var members = await GetGroupByIdAsync(deviceId);
        var active = members.Where(d => !d.IsDeleted).ToList();
        if (active.Count == 0) throw new InvalidOperationException("Device not found.");
        var allIps = active.SelectMany(d => d.IpAddresses).ToList();
        if (allIps.Any(i => IsOnline(i.LastSeenAt)))
            throw new InvalidOperationException("Device is currently online. Only offline devices can be removed.");
        foreach (var device in active)
        {
            device.IsDeleted = true;
            device.DeletedAt = DateTime.UtcNow;
            foreach (var ip in device.IpAddresses)
                ip.OwnerDeleted = true;
            await _peer.FanOutDeleteAsync(device.Mac);
        }
        await _db.SaveChangesAsync();
        Touch();
    }

    public async Task RestoreAsync(int deviceId)
    {
        var members = (await GetGroupByIdAsync(deviceId)).Where(d => d.IsDeleted).ToList();
        if (members.Count == 0) throw new InvalidOperationException("Device not found in recycle bin.");
        foreach (var device in members)
        {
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
        }
        await _db.SaveChangesAsync();
        Touch();
    }

    /// <summary>Permanently deletes a device from the recycle bin.</summary>
    public async Task PurgeAsync(int deviceId)
    {
        var members = (await GetGroupByIdAsync(deviceId)).Where(d => d.IsDeleted).ToList();
        if (members.Count == 0) throw new InvalidOperationException("Device not found in recycle bin.");
        foreach (var device in members)
        {
            _db.DeviceIpAddresses.RemoveRange(device.IpAddresses);
            _db.Devices.Remove(device);
        }
        await _db.SaveChangesAsync();
        Touch();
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
        Touch();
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
        Touch();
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
        Touch();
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
        Touch();
    }

    // ================= multi-site: MAC-based edits (local apply + fan-out to peers) ==========

    public async Task RenameByMacAsync(string mac, string? name)
    {
        var members = (await GetGroupByMacAsync(mac)).Where(d => !d.IsDeleted).ToList();
        foreach (var dev in members)
        {
            dev.Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
            await _peer.FanOutDeviceUpdateAsync(dev.Mac, dev.Name, null);
        }
        if (members.Count > 0) await _db.SaveChangesAsync();
        else await _peer.FanOutDeviceUpdateAsync(mac, name, null);
        Touch();
    }

    public async Task SetHiddenByMacAsync(string mac, bool hidden)
    {
        var members = (await GetGroupByMacAsync(mac)).Where(d => !d.IsDeleted).ToList();
        foreach (var dev in members)
        {
            dev.IsHidden = hidden;
            await _peer.FanOutDeviceUpdateAsync(dev.Mac, null, hidden);
        }
        if (members.Count > 0) await _db.SaveChangesAsync();
        else await _peer.FanOutDeviceUpdateAsync(mac, null, hidden);
        Touch();
    }

    public async Task DeleteByMacAsync(string mac)
    {
        var members = (await GetGroupByMacAsync(mac)).Where(d => !d.IsDeleted).ToList();
        if (members.Count == 0)
        {
            await _peer.FanOutDeleteAsync(mac);
            Touch();
            return;
        }
        if (members.SelectMany(d => d.IpAddresses).Any(i => IsOnline(i.LastSeenAt)))
            throw new InvalidOperationException("Device is currently online. Only offline devices can be removed.");
        foreach (var dev in members)
        {
            dev.IsDeleted = true;
            dev.DeletedAt = DateTime.UtcNow;
            foreach (var ip in dev.IpAddresses) ip.OwnerDeleted = true;
            await _peer.FanOutDeleteAsync(dev.Mac);
        }
        await _db.SaveChangesAsync();
        Touch();
    }

    public async Task AddIpByMacAsync(string mac, string ip)
    {
        var dev = await _db.Devices.FirstOrDefaultAsync(d => d.Mac == mac && !d.IsDeleted);
        if (dev != null)
            await AddIpAsync(dev.Id, ip); // also fans the IP add out to peers
        else
            // the device lives on a peer site — let that site apply the IP
            await _peer.FanOutIpAddAsync(mac, ip.Trim());
        Touch();
    }

    public async Task RemoveIpByMacAsync(string mac, string ip)
    {
        // The IP may belong to any MAC of the (possibly merged) device — the active IP row is unique per site.
        var row = await _db.DeviceIpAddresses.FirstOrDefaultAsync(i => i.IpAddress == ip && !i.OwnerDeleted);
        if (row != null)
        {
            _db.DeviceIpAddresses.Remove(row);
            await _db.SaveChangesAsync();
        }
        await _peer.FanOutIpRemoveAsync(ip);
        Touch();
    }

    /// <summary>
    /// Merges the devices containing macA and macB into one logical device (all their MACs
    /// and IPs). The first non-empty name wins; hidden is OR-ed across all rows.
    /// Synced to all connected peer sites.
    /// </summary>
    public Task MergeByMacAsync(string macA, string macB) =>
        MergeByMacsAsync(macA, new List<string> { macB });

    /// <summary>
    /// Merges the device containing targetMac with the devices containing the other MACs
    /// (multi-select). MACs that are not known on this site are still included in the peer
    /// fan-out, so the site that owns them applies the merge too. Synced to all peers.
    /// </summary>
    public async Task MergeByMacsAsync(string targetMac, List<string> otherMacs)
    {
        var allMacs = new List<string> { targetMac }
            .Concat(otherMacs ?? new List<string>())
            .Select(m => IpNet.NormalizeMac(m))
            .Distinct()
            .ToList();
        if (allMacs.Count < 2)
            throw new InvalidOperationException("Select at least one other device to merge.");
        var members = new List<Device>();
        foreach (var mac in allMacs)
            members.AddRange((await GetGroupByMacAsync(mac)).Where(d => !d.IsDeleted));
        members = members.DistinctBy(d => d.Mac).ToList();
        if (members.Count == 0)
            throw new InvalidOperationException("None of those MACs is an active device on this site.");
        var key = members.Select(m => m.GroupKey).FirstOrDefault(k => k != null) ?? Guid.NewGuid().ToString("N");
        var name = members.Select(m => m.Name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
        var hidden = members.Any(m => m.IsHidden);
        foreach (var m in members)
        {
            m.GroupKey = key;
            m.Name = name;
            m.IsHidden = hidden;
        }
        await _db.SaveChangesAsync();
        await _peer.FanOutMergeAsync(key, allMacs, name);
        Touch();
    }

    /// <summary>All local devices except the one containing excludeMac — the merge picker's options.</summary>
    public async Task<List<DeviceDto>> GetMergeCandidatesAsync(string excludeMac)
    {
        var ports = await GetPortListsAsync();
        var rows = await LoadDevices(includeDeleted: false);
        var excluded = (await GetGroupByMacAsync(excludeMac)).Select(d => d.Mac).ToHashSet();
        return GroupRows(rows)
            .Where(g => !g.Any(m => excluded.Contains(m.Mac)))
            .Select(g => MapGroup(g, ports))
            .OrderBy(d => d.Name ?? d.Mac)
            .ToList();
    }

    /// <summary>Splits one MAC back out of its merged device (the rest of the group stays merged). Synced to all peers.</summary>
    public async Task SplitByMacAsync(string mac)
    {
        mac = IpNet.NormalizeMac(mac);
        var row = await _db.Devices.FirstOrDefaultAsync(d => d.Mac == mac)
            ?? throw new InvalidOperationException("Device not found.");
        if (row.GroupKey == null)
            throw new InvalidOperationException("This MAC is not merged into a device with other MACs.");
        var key = row.GroupKey;
        row.GroupKey = null;
        await _db.SaveChangesAsync();
        await _peer.FanOutSplitAsync(mac, key);
        Touch();
    }

    /// <summary>Local device by MAC, or a merged view of the peer site's device.</summary>
    public async Task<DeviceDto?> GetDeviceByMacAsync(string mac)
    {
        var local = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Mac == mac);
        if (local != null)
        {
            var members = local.GroupKey == null
                ? await _db.Devices.AsNoTracking().Include(d => d.IpAddresses).ThenInclude(i => i.Subnet)
                    .Where(d => d.Id == local.Id).ToListAsync()
                : await _db.Devices.AsNoTracking().Include(d => d.IpAddresses).ThenInclude(i => i.Subnet)
                    .Where(d => d.GroupKey == local.GroupKey).ToListAsync();
            var merged = await MergeWithPeersAsync(new List<DeviceDto> { MapGroup(members, await GetPortListsAsync()) }, null);
            return merged.FirstOrDefault();
        }
        foreach (var (site, snap) in await _peer.FetchAllAsync())
        {
            if (snap == null) continue;
            var rd = snap.Devices.FirstOrDefault(d => d.Mac == mac || (d.Macs != null && d.Macs.Contains(mac)));
            if (rd != null)
            {
                var dto = MapRemote(rd, snap, await GetPortListsAsync());
                return dto with { SiteNames = ComputeSiteNames(dto) };
            }
        }
        return null;
    }

    private DeviceDto MapRemote(RemoteDeviceDto rd, PeerSnapshot snap, PortLists ports) =>
        new(0, rd.Mac, _oui.VendorForMac(rd.Mac), rd.Name, rd.IsHidden, false,
            DateTime.UtcNow, null, rd.LastSeenAt, rd.Ips.Any(i => i.Online),
            rd.Ips.Select(i =>
            {
                var open = string.IsNullOrEmpty(i.OpenPorts) ? Array.Empty<int>()
                    : i.OpenPorts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();
                var vncPort = open.FirstOrDefault(p => ports.Vnc.Contains(p));
                var sshPort = open.FirstOrDefault(p => ports.Ssh.Contains(p));
                var httpPort = open.FirstOrDefault(p => ports.Http.Contains(p));
                return new IpDto(i.Id, i.IpAddress, null, i.Network, Enum.Parse<IpSource>(i.Source),
                    DateTime.UtcNow, i.LastSeenAt, i.Online,
                    httpPort == 0 ? null : $"{(httpPort is 443 or 8443 ? "https" : "http")}://{i.IpAddress}:{httpPort}",
                    i.OpenPorts, snap.SiteUrl, snap.SiteName, i.Mac ?? rd.Mac,
                    vncPort == 0 ? null : vncPort,
                    sshPort == 0 ? null : sshPort);
            }).ToList(),
            snap.SiteName,
            null,
            (rd.Macs != null && rd.Macs.Count > 0 ? rd.Macs : new List<string> { rd.Mac }));

    /// <summary>
    /// Merges local device groups with peer devices across sites: any shared MAC unions the
    /// groups, so a multi-MAC device merged on one site also joins the peer's device that
    /// shares a MAC. Remote IPs are merged in (filtered to one network when onlyNetwork is set).
    /// </summary>
    private async Task<List<DeviceDto>> MergeWithPeersAsync(List<DeviceDto> localDtos, string? onlyNetwork)
    {
        var peers = await _peer.FetchAllAsync();
        var ports = await GetPortListsAsync();
        var result = localDtos
            .Select(d => d with { Macs = (d.Macs != null && d.Macs.Count > 0 ? d.Macs : new List<string> { d.Mac }) })
            .ToList();
        var byMac = new Dictionary<string, DeviceDto>();
        foreach (var d in result)
            foreach (var m in d.Macs!)
                if (!byMac.ContainsKey(m)) byMac[m] = d;

        foreach (var (site, snap) in peers)
        {
            if (snap == null) continue;
            foreach (var rd in snap.Devices)
            {
                var macs = (rd.Macs != null && rd.Macs.Count > 0 ? rd.Macs : new List<string> { rd.Mac }).ToList();
                if (onlyNetwork != null && !rd.Ips.Any(i => i.Network == onlyNetwork)) continue;

                var matched = macs.Select(m => byMac.TryGetValue(m, out var d) ? d : null)
                    .OfType<DeviceDto>().Distinct().ToList();
                var rdto = MapRemote(rd, snap, ports) with { Macs = macs };
                if (onlyNetwork != null)
                    rdto = rdto with { IpAddresses = rdto.IpAddresses.Where(i => i.SubnetNetwork == onlyNetwork).ToList() };

                if (matched.Count == 0)
                {
                    result.Add(rdto);
                    foreach (var m in macs) byMac[m] = rdto;
                    continue;
                }

                var target = matched[0];
                var ips = target.IpAddresses.ToList();
                var allMacs = target.Macs!.ToList();
                var extras = matched.Skip(1).Append(rdto).ToList();
                foreach (var extra in extras)
                {
                    ips.AddRange(extra.IpAddresses);
                    foreach (var m in extra.Macs!) if (!allMacs.Contains(m)) allMacs.Add(m);
                }
                var lastSeen = new[] { target.LastSeenAt, rdto.LastSeenAt }
                    .Where(v => v.HasValue).OrderByDescending(v => v).FirstOrDefault();
                var merged = target with
                {
                    IpAddresses = ips,
                    Macs = allMacs,
                    Online = target.Online || rdto.Online,
                    LastSeenAt = lastSeen,
                    Name = target.Name ?? rdto.Name,
                    IsHidden = target.IsHidden || rdto.IsHidden,
                };
                result[result.IndexOf(target)] = merged;
                foreach (var m in allMacs) byMac[m] = merged;
                foreach (var extra in matched.Skip(1))
                    result.Remove(extra);
            }
        }
        return result.Select(d => d with { SiteNames = ComputeSiteNames(d) }).ToList();
    }

    /// <summary>Console/terminal target for an IP row: address + detected port. Never includes credentials.</summary>
    public async Task<ConsoleTarget?> GetConsoleTargetAsync(int ipId, string kind)
    {
        var row = await _db.DeviceIpAddresses.AsNoTracking().Include(i => i.Device)
            .FirstOrDefaultAsync(i => i.Id == ipId);
        if (row == null || row.Device.IsDeleted) return null;
        var ports = await GetPortListsAsync();
        var open = ParseOpenPorts(row.OpenPorts);
        var port = kind == "vnc"
            ? open.FirstOrDefault(p => ports.Vnc.Contains(p))
            : open.FirstOrDefault(p => ports.Ssh.Contains(p));
        return new ConsoleTarget(row.Id, row.IpAddress,
            port == 0 ? (kind == "vnc" ? 5900 : 22) : port, row.DeviceId, row.Device.Mac);
    }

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

        // merge local device groups with peer devices: shared MACs union the groups,
        // remote IPs are merged in, remote-only devices are added with their site
        var devices = await MergeWithPeersAsync(local.Devices, onlyNetwork: null);

        // discovered cards are merged too: unnamed devices + unclaimed online IPs from ALL sites
        var unnamed = devices.Where(d => IsUnnamed(d) && !d.IsHidden && d.IpAddresses.Count > 0)
            .OrderByDescending(d => d.LastSeenAt).ToList();
        var unclaimed = local.UnclaimedIps.ToList();
        foreach (var (site, snap) in peers)
        {
            if (snap?.UnclaimedIps == null) continue;
            foreach (var ip in snap.UnclaimedIps)
                unclaimed.Add(new UnclaimedIpDto(ip, snap.SiteUrl, snap.SiteName));
        }
        unclaimed = unclaimed.OrderBy(u => IpNet.ToUint(u.Ip)).ToList();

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
            var unclaimedCount = unclaimed.Count(u => IpNet.Contains(network, u.Ip));
            stats.Add(new SubnetStatDto(localId, name, network, devs.Count, devs.Count(d => d.Online),
                devs.Count(IsUnnamed), unclaimedCount, IpNet.SubnetKey(network), sites));
        }

        var visible = devices.Where(d => !d.IsHidden).OrderBy(d => d.Name ?? d.Mac).ToList();
        var hidden = devices.Where(d => d.IsHidden).OrderBy(d => d.Name ?? d.Mac).ToList();
        return new DashboardModel(unnamed, unclaimed, stats, visible, hidden);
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

        // merged devices: local device groups with an IP in this network + peer devices with an IP in it
        var mergedAll = await LoadDevices(includeDeleted: false);
        var localGroups = GroupRows(mergedAll)
            .Where(g => g.Any(m => m.IpAddresses.Any(i => i.SubnetId == localSubnet?.Id || (localSubnet == null && IpNet.Contains(network, i.IpAddress)))))
            .ToList();
        var dtos = await MergeWithPeersAsync(localGroups.Select(g => MapGroup(g, ports)).ToList(), network);

        var unnamed = dtos.Where(d => IsUnnamed(d) && !d.IsHidden).OrderByDescending(d => d.LastSeenAt).ToList();
        var online = dtos.Where(d => !IsUnnamed(d) && !d.IsHidden && d.Online).OrderBy(d => d.Name).ToList();
        var offline = dtos.Where(d => !IsUnnamed(d) && !d.IsHidden && !d.Online).OrderBy(d => d.Name).ToList();
        var hidden = dtos.Where(d => d.IsHidden).OrderBy(d => d.Name ?? d.Mac).ToList();

        var allDevices = await LoadDevices(includeDeleted: false);
        var ownedIps = new HashSet<string>(allDevices.SelectMany(d => d.IpAddresses).Select(i => i.IpAddress));
        var subnets = localSubnet != null ? new List<Subnet> { localSubnet } : new List<Subnet>();
        var unclaimed = await GetUnclaimedAsync(subnets, localSubnet?.Id, ownedIps);
        foreach (var (site, snap) in peers)
        {
            if (snap?.UnclaimedIps == null) continue;
            foreach (var ip in snap.UnclaimedIps.Where(ip => IpNet.Contains(network, ip)))
                unclaimed.Add(new UnclaimedIpDto(ip, snap.SiteUrl, snap.SiteName));
        }
        unclaimed = unclaimed.OrderBy(u => IpNet.ToUint(u.Ip)).ToList();
        var hiddenUnclaimed = (await GetHiddenUnclaimedAsync()).Where(ip => IpNet.Contains(network, ip)).OrderBy(IpNet.ToUint).ToList();

        var stat = new SubnetStatDto(localSubnet?.Id ?? 0, name, network, dtos.Count, online.Count, unnamed.Count, unclaimed.Count, IpNet.SubnetKey(network), sites);
        return new SubnetModel(stat, unnamed, unclaimed, hiddenUnclaimed, online, offline, hidden, localSubnet?.Id);
    }
}
