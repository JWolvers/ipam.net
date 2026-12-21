using System.Diagnostics;
using System.Text.Json;
using Ipam.Data;
using Microsoft.EntityFrameworkCore;

namespace Ipam.Services;

public class ScanInfo
{
    public DateTime? LastScanAt { get; set; }
    public int LastScanMs { get; set; }
    public int LastOnline { get; set; }
    public string? LastError { get; set; }
}

/// <summary>
/// Runs discovery scans: a ping sweep of all configured subnets (plus all known device IPs)
/// plus ARP-table MAC discovery when the app is in the LAN's network namespace. No elevated
/// permissions needed. Online IPs that belong to no device are surfaced as "unclaimed" so the
/// user can claim them (assign a MAC/name) from the UI. Also port-scans online device IPs
/// and refreshes VNC thumbnails.
/// </summary>
public class DiscoveryCoordinator
{
    public const string LastOnlineKey = "last_online_ips";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly IServiceProvider _services;
    private readonly IpamSettings _settings;

    public ScanInfo Info { get; } = new();

    public DiscoveryCoordinator(IServiceProvider services, IpamSettings settings)
    {
        _services = services;
        _settings = settings;
    }

    public async Task RunScanAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        var sw = Stopwatch.StartNew();
        try
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            var ping = scope.ServiceProvider.GetRequiredService<PingService>();

            var now = DateTime.UtcNow;
            var subnets = await db.Subnets.AsNoTracking().ToListAsync(ct);

            // Candidate addresses: every host of every subnet + all IPs already known.
            var candidates = new HashSet<string>();
            foreach (var s in subnets)
                foreach (var h in IpNet.Hosts(s.Network))
                    candidates.Add(h);
            candidates.UnionWith(await db.DeviceIpAddresses.AsNoTracking().Select(i => i.IpAddress).ToListAsync(ct));

            var online = new HashSet<string>(await ping.SweepAsync(candidates, timeoutMs: 700, maxDegree: 128));

            // MAC discovery from the ARP table — needs no special permissions; only useful when
            // this is the LAN's ARP table (running on the host, or in a bridged LXC on vmbr0).
            bool InSubnets(string ip) => subnets.Any(s => IpNet.Contains(s.Network, ip));
            var discovered = new Dictionary<string, string>();
            foreach (var kv in scope.ServiceProvider.GetRequiredService<ArpTableService>().GetArpTable())
                if (InSubnets(kv.Key) && online.Contains(kv.Key) && IpNet.IsValidMac(kv.Value))
                    discovered[kv.Key] = kv.Value;

            var ipRows = await ApplyDiscoveredAsync(db, discovered, online, subnets, now, ct);

            // Update last-seen on all known device IPs.
            foreach (var row in ipRows.Where(r => online.Contains(r.IpAddress)))
                row.LastSeenAt = now;

            var devices = await db.Devices.Include(d => d.IpAddresses).ToListAsync(ct);
            foreach (var dev in devices.Where(d => !d.IsDeleted))
                dev.LastSeenAt = dev.IpAddresses
                    .Select(i => i.LastSeenAt)
                    .Where(v => v.HasValue)
                    .OrderByDescending(v => v)
                    .FirstOrDefault();

            // Port-scan online device IPs with the configured scan ports; derive VNC port from the VNC port list.
            var scanSpec = (await db.AppSettings.FirstOrDefaultAsync(a => a.Key == DeviceService.ScanPortsKey, ct))?.Value;
            var vncSpec = (await db.AppSettings.FirstOrDefaultAsync(a => a.Key == DeviceService.VncPortsKey, ct))?.Value;
            var scanPorts = Ports.Parse(string.IsNullOrWhiteSpace(scanSpec) ? DeviceService.DefaultScanPorts : scanSpec);
            var vncPorts = new HashSet<int>(Ports.Parse(string.IsNullOrWhiteSpace(vncSpec) ? DeviceService.DefaultVncPorts : vncSpec));
            if (scanPorts.Count > 0)
            {
                var scanner = scope.ServiceProvider.GetRequiredService<PortScanService>();
                var onlineRows = ipRows.Where(r => !r.OwnerDeleted && online.Contains(r.IpAddress)).Take(128).ToList();
                using var sem = new SemaphoreSlim(8);
                var scanTasks = onlineRows.Select(async r =>
                {
                    await sem.WaitAsync(ct);
                    try
                    {
                        var openPorts = await scanner.ScanAsync(r.IpAddress, scanPorts, ct);
                        r.OpenPorts = openPorts.Count == 0 ? null : string.Join(",", openPorts);
                        r.VncPort = openPorts.FirstOrDefault(vncPorts.Contains);
                    }
                    catch { }
                    finally { sem.Release(); }
                });
                await Task.WhenAll(scanTasks);
            }

            await db.SaveChangesAsync(ct);

            // Persist the online set so the UI can show unclaimed online IPs per subnet.
            var onlineJson = JsonSerializer.Serialize(online.OrderBy(IpNet.ToUint).ToList());
            var onlineSetting = await db.AppSettings.FirstOrDefaultAsync(a => a.Key == LastOnlineKey, ct);
            if (onlineSetting == null)
                db.AppSettings.Add(new AppSetting { Key = LastOnlineKey, Value = onlineJson });
            else
                onlineSetting.Value = onlineJson;
            await db.SaveChangesAsync(ct);

            // Refresh stale VNC thumbnails (online devices only, capped per scan).
            await CaptureThumbnailsAsync(now, online, ct);

            Info.LastScanAt = now;
            Info.LastScanMs = (int)sw.ElapsedMilliseconds;
            Info.LastOnline = online.Count;
            Info.LastError = null;
        }
        catch (Exception ex)
        {
            Info.LastError = ex.Message;
            throw;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Upserts devices (by MAC, never auto-named) and their discovered IPs from an
    /// ip->mac map; auto-removes discovered IPs that vanished. Returns all IP rows.
    /// </summary>
    public async Task<List<DeviceIpAddress>> ApplyDiscoveredAsync(
        IpamDbContext db,
        Dictionary<string, string> discovered,
        HashSet<string> online,
        List<Subnet> subnets,
        DateTime now,
        CancellationToken ct)
    {
        var devices = await db.Devices.Include(d => d.IpAddresses).ToListAsync(ct);
        var byMac = devices.GroupBy(d => d.Mac).ToDictionary(g => g.Key, g => g.First());

        // create devices for newly seen MACs (never auto-named)
        var newDevices = new List<Device>();
        foreach (var mac in discovered.Values.Distinct())
        {
            if (!byMac.ContainsKey(mac))
            {
                var dev = new Device { Mac = mac, CreatedAt = now };
                db.Devices.Add(dev);
                byMac[mac] = dev;
                newDevices.Add(dev);
            }
        }
        await db.SaveChangesAsync(ct);

        var ipRows = await db.DeviceIpAddresses.ToListAsync(ct);
        foreach (var (ip, mac) in discovered)
        {
            var dev = byMac[mac];
            if (dev.IsDeleted) continue; // keep recycle-bin devices untouched
            var row = ipRows.FirstOrDefault(r => r.DeviceId == dev.Id && r.IpAddress == ip);
            if (row == null)
            {
                row = new DeviceIpAddress
                {
                    DeviceId = dev.Id,
                    IpAddress = ip,
                    Source = IpSource.Discovered,
                    AddedAt = now,
                    SubnetId = subnets.FirstOrDefault(s => IpNet.Contains(s.Network, ip))?.Id,
                    OwnerDeleted = false
                };
                db.DeviceIpAddresses.Add(row);
                ipRows.Add(row);
            }
            if (online.Contains(ip))
                row.LastSeenAt = now;
        }

        // auto-remove discovered IPs that vanished (manual IPs are kept)
        foreach (var row in ipRows.Where(r => r.Source == IpSource.Discovered && !r.OwnerDeleted).ToList())
        {
            if (!discovered.ContainsKey(row.IpAddress) && !online.Contains(row.IpAddress))
            {
                db.DeviceIpAddresses.Remove(row);
                ipRows.Remove(row);
            }
        }

        await db.SaveChangesAsync(ct);
        return ipRows;
    }

    private async Task CaptureThumbnailsAsync(DateTime now, HashSet<string> online, CancellationToken ct)
    {
        List<DeviceIpAddress> stale;
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            stale = await db.DeviceIpAddresses.AsNoTracking().Include(i => i.Device)
                .Where(i => !i.OwnerDeleted && i.VncPort != null && i.LastSeenAt != null)
                .ToListAsync(ct);
        }
        var targets = stale
            .Where(r => online.Contains(r.IpAddress)
                        && (r.ThumbnailAt == null || now - r.ThumbnailAt.Value > TimeSpan.FromMinutes(5)))
            .Take(8)
            .ToList();
        if (targets.Count == 0) return;

        using var sem = new SemaphoreSlim(4);
        var tasks = targets.Select(async r =>
        {
            await sem.WaitAsync(ct);
            try
            {
                using var scope = _services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
                var shot = scope.ServiceProvider.GetRequiredService<VncScreenshotService>();
                var fallback = await db.AppSettings.FirstOrDefaultAsync(a => a.Key == DeviceService.DefaultVncPasswordKey, ct);
                var password = r.Device.VncPassword ?? fallback?.Value;
                var png = await shot.CaptureAsync(r.IpAddress, r.VncPort!.Value, password, 6000, ct);
                if (png != null)
                {
                    var row = await db.DeviceIpAddresses.FirstAsync(i => i.Id == r.Id, ct);
                    row.Thumbnail = png;
                    row.ThumbnailAt = DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                }
            }
            catch { }
            finally { sem.Release(); }
        });
        await Task.WhenAll(tasks);
    }
}
