using System.Diagnostics;
using System.Net;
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
/// and port-scans them.
/// </summary>
public class DiscoveryCoordinator
{
    public const string LastOnlineKey = "last_online_ips";
    public const string LastHostnamesKey = "last_hostnames"; // JSON { ip: hostname } from the last scan (PTR)
    public const string LastScanAtKey = "last_scan_at";
    public const string LastScanMsKey = "last_scan_ms";
    public const string LastScanOnlineKey = "last_scan_online";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly IServiceProvider _services;
    private readonly IpamSettings _settings;
    private readonly ChangeNotifier _notifier;

    public ScanInfo Info { get; } = new();

    public DiscoveryCoordinator(IServiceProvider services, IpamSettings settings, ChangeNotifier notifier)
    {
        _services = services;
        _settings = settings;
        _notifier = notifier;
    }

    /// <summary>Load the persisted last-scan info so the status bar is correct right after a restart.</summary>
    public async Task LoadPersistedInfoAsync()
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
        var rows = await db.AppSettings
            .Where(a => a.Key == LastScanAtKey || a.Key == LastScanMsKey || a.Key == LastScanOnlineKey)
            .ToListAsync();
        var at = rows.FirstOrDefault(r => r.Key == LastScanAtKey)?.Value;
        if (DateTime.TryParse(at, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var dt))
            Info.LastScanAt = dt;
        if (int.TryParse(rows.FirstOrDefault(r => r.Key == LastScanMsKey)?.Value, out var ms))
            Info.LastScanMs = ms;
        if (int.TryParse(rows.FirstOrDefault(r => r.Key == LastScanOnlineKey)?.Value, out var online))
            Info.LastOnline = online;
    }

    private static async Task SetSettingAsync(IpamDbContext db, string key, string value, CancellationToken ct)
    {
        var s = await db.AppSettings.FirstOrDefaultAsync(a => a.Key == key, ct);
        if (s == null) db.AppSettings.Add(new AppSetting { Key = key, Value = value });
        else s.Value = value;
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

            // Port-scan online device IPs with the configured scan ports.
            // Probe the union of ALL port lists (scan + HTTP + VNC + SSH), deduplicated, so a
            // port only has to be listed in its category list to get scanned.
            var scanPorts = new List<int>();
            foreach (var (key, def) in new (string Key, string Def)[]
            {
                (DeviceService.ScanPortsKey, DeviceService.DefaultScanPorts),
                (DeviceService.HttpPortsKey, DeviceService.DefaultHttpPorts),
                (DeviceService.VncPortsKey, DeviceService.DefaultVncPorts),
                (DeviceService.SshPortsKey, DeviceService.DefaultSshPorts),
            })
            {
                var spec = (await db.AppSettings.FirstOrDefaultAsync(a => a.Key == key, ct))?.Value;
                scanPorts.AddRange(Ports.Parse(string.IsNullOrWhiteSpace(spec) ? def : spec));
            }
            scanPorts = scanPorts.Distinct().OrderBy(p => p).ToList();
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
                    }
                    catch { }
                    finally { sem.Release(); }
                });
                await Task.WhenAll(scanTasks);
            }

            // Reverse-DNS (PTR) hostnames for online in-subnet IPs — a display hint only,
            // never used to name devices automatically. Best effort, 1.5 s timeout each.
            var hostnames = new Dictionary<string, string>();
            var ptrTargets = online.Where(ip => subnets.Any(s => IpNet.Contains(s.Network, ip))).Take(256).ToList();
            using (var ptrSem = new SemaphoreSlim(16))
            {
                var ptrTasks = ptrTargets.Select(async ip =>
                {
                    await ptrSem.WaitAsync(ct);
                    try
                    {
                        var lookup = Dns.GetHostEntryAsync(ip);
                        var done = await Task.WhenAny(lookup, Task.Delay(1500, ct));
                        if (done == lookup && lookup.IsCompletedSuccessfully)
                        {
                            var host = lookup.Result.HostName.TrimEnd('.');
                            if (!string.IsNullOrWhiteSpace(host) && host != ip)
                            {
                                lock (hostnames) hostnames[ip] = host;
                                foreach (var row in ipRows.Where(r => r.IpAddress == ip && !r.OwnerDeleted))
                                    row.Hostname = host;
                            }
                        }
                    }
                    catch { }
                    finally { ptrSem.Release(); }
                });
                await Task.WhenAll(ptrTasks);
            }

            await db.SaveChangesAsync(ct);

            // Persist the online set so the UI can show unclaimed online IPs per subnet.
            var onlineJson = JsonSerializer.Serialize(online.OrderBy(IpNet.ToUint).ToList());
            var onlineSetting = await db.AppSettings.FirstOrDefaultAsync(a => a.Key == LastOnlineKey, ct);
            if (onlineSetting == null)
                db.AppSettings.Add(new AppSetting { Key = LastOnlineKey, Value = onlineJson });
            else
                onlineSetting.Value = onlineJson;
            await SetSettingAsync(db, LastHostnamesKey, JsonSerializer.Serialize(hostnames), ct);
            await db.SaveChangesAsync(ct);

            Info.LastScanAt = now;
            Info.LastScanMs = (int)sw.ElapsedMilliseconds;
            Info.LastOnline = online.Count;
            Info.LastError = null;

            // Persist the last-scan info so the status bar survives restarts.
            await SetSettingAsync(db, LastScanAtKey, now.ToString("O"), ct);
            await SetSettingAsync(db, LastScanMsKey, Info.LastScanMs.ToString(), ct);
            await SetSettingAsync(db, LastScanOnlineKey, Info.LastOnline.ToString(), ct);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            Info.LastError = ex.Message;
            throw;
        }
        finally
        {
            _lock.Release();
            // push the new scan results (and status-bar info) to all open pages immediately
            _notifier.Notify();
        }
    }

    /// <summary>
    /// Upserts devices (by MAC, never auto-named) and their discovered IPs from an
    /// ip->mac map, then reconciles:
    ///  - an IP now seen on a different MAC is removed from the old device (even if that
    ///    device is offline — the IP is in use by someone else);
    ///  - a discovered IP that stopped answering is removed only if the device is still
    ///    reachable via another IP (any subnet) — otherwise the device may just be offline;
    ///  - an offline device left with no IPs at all is moved to the recycle bin.
    /// Returns all active IP rows.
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
        // logical devices (merged multi-MAC groups): map every member row id -> all member ids
        var membersOf = new Dictionary<int, HashSet<int>>();
        foreach (var g in devices.GroupBy(d => d.GroupKey ?? ("mac:" + d.Mac)))
        {
            var ids = g.Select(d => d.Id).ToHashSet();
            foreach (var id in ids) membersOf[id] = ids;
        }

        // create devices for newly seen MACs (never auto-named)
        foreach (var mac in discovered.Values.Distinct())
        {
            if (!byMac.ContainsKey(mac))
            {
                var dev = new Device { Mac = mac, CreatedAt = now };
                db.Devices.Add(dev);
                byMac[mac] = dev;
            }
        }
        await db.SaveChangesAsync(ct);

        var ipRows = await db.DeviceIpAddresses.ToListAsync(ct);
        var removedFromDevice = new Dictionary<int, int>(); // deviceId -> IPs removed this scan

        // 1) IP conflicts: the IP now belongs to another device's MAC -> take it from the old device.
        foreach (var (ip, mac) in discovered)
        {
            var dev = byMac[mac];
            var existing = ipRows.FirstOrDefault(r => r.IpAddress == ip && !r.OwnerDeleted);
            if (existing != null && existing.DeviceId != dev.Id)
            {
                db.DeviceIpAddresses.Remove(existing);
                ipRows.Remove(existing);
                removedFromDevice[existing.DeviceId] = removedFromDevice.GetValueOrDefault(existing.DeviceId) + 1;
            }
        }
        // save removals first so the per-site unique index doesn't block the re-add below
        await db.SaveChangesAsync(ct);

        // 2) add newly discovered IPs to their device (by MAC) and refresh last-seen.
        foreach (var (ip, mac) in discovered)
        {
            var dev = byMac[mac];
            if (dev.IsDeleted) continue; // keep recycle-bin devices untouched
            var row = ipRows.FirstOrDefault(r => r.DeviceId == dev.Id && r.IpAddress == ip);
            if (row == null)
            {
                var subnet = subnets.FirstOrDefault(s => IpNet.Contains(s.Network, ip));
                row = new DeviceIpAddress
                {
                    DeviceId = dev.Id,
                    IpAddress = ip,
                    Source = IpSource.Discovered,
                    AddedAt = now,
                    SubnetId = subnet?.Id,
                    OwnerDeleted = false
                };
                db.DeviceIpAddresses.Add(row);
                ipRows.Add(row);
            }
            if (online.Contains(ip))
                row.LastSeenAt = now;
        }

        // 3) stale discovered IPs: remove only when the device is reachable via another IP
        //    (the device may otherwise just be offline). Manual IPs are always kept.
        foreach (var row in ipRows.Where(r => r.Source == IpSource.Discovered && !r.OwnerDeleted).ToList())
        {
            if (!discovered.ContainsKey(row.IpAddress) && !online.Contains(row.IpAddress))
            {
                var siblings = membersOf.GetValueOrDefault(row.DeviceId) ?? new HashSet<int> { row.DeviceId };
                var onlineElsewhere = ipRows.Any(r2 => siblings.Contains(r2.DeviceId) && !r2.OwnerDeleted
                                                        && r2.Id != row.Id && online.Contains(r2.IpAddress));
                if (onlineElsewhere)
                {
                    db.DeviceIpAddresses.Remove(row);
                    ipRows.Remove(row);
                    removedFromDevice[row.DeviceId] = removedFromDevice.GetValueOrDefault(row.DeviceId) + 1;
                }
            }
        }

        // 4) auto-recycle: an offline logical device (a MAC row or a merged multi-MAC group)
        //    that lost its last IP(s) this scan goes to the recycle bin.
        foreach (var g in devices.Where(d => !d.IsDeleted).GroupBy(d => d.GroupKey ?? ("mac:" + d.Mac)))
        {
            var memberIds = g.Select(d => d.Id).ToHashSet();
            var activeRows = ipRows.Count(r => memberIds.Contains(r.DeviceId) && !r.OwnerDeleted);
            if (activeRows == 0 && g.Any(d => removedFromDevice.ContainsKey(d.Id)))
            {
                foreach (var dev in g)
                {
                    dev.IsDeleted = true;
                    dev.DeletedAt = now;
                    foreach (var row in ipRows.Where(r => r.DeviceId == dev.Id))
                        row.OwnerDeleted = true;
                }
            }
        }

        await db.SaveChangesAsync(ct);
        return ipRows.Where(r => !r.OwnerDeleted).ToList();
    }
}
