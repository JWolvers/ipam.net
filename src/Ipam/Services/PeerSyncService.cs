using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Ipam.Data;
using Microsoft.EntityFrameworkCore;

namespace Ipam.Services;

// DTOs exchanged over the peer API. Devices are identified by MAC; IPs are site-specific.
public record RemoteIpDto(int Id, string IpAddress, string? Network, bool Online, DateTime? LastSeenAt, string? OpenPorts, string Source, string? Mac = null);
// Mac = first MAC of the device; Macs = all MACs when the device is a merged multi-MAC
// device on the peer (null from older peers = just Mac). GroupKey identifies the merge.
public record RemoteDeviceDto(string Mac, string? Name, bool IsHidden, DateTime? LastSeenAt, List<RemoteIpDto> Ips,
    List<string>? Macs = null, string? GroupKey = null);
public record RemoteSubnetDto(int Id, string Name, string Network);
public record PeerSnapshot(string SiteName, string SiteUrl, List<RemoteSubnetDto> Subnets, List<RemoteDeviceDto> Devices,
    List<string>? UnclaimedIps = null); // online IPs in this site's subnets, not owned by any device, not hidden there

public record PeerRequest(string Name, string Url, string Secret);
public record PeerAccept(string Url, string Key);
public record PeerDeviceUpdate(string Mac, string? Name, bool? IsHidden);
public record PeerIpChange(string Mac, string Ip);

public record PeerMerge(string GroupKey, List<string> Macs, string? Name);

public record PeerSplit(string Mac, string GroupKey);

public record PeerUnclaimedHide(string Ip, bool Hidden);

/// <summary>
/// Peer-to-peer multi-site support. No master/slave: every instance keeps its own devices,
/// IPs and subnets locally; instances exchange snapshots over HTTP and merge them for the
/// UI. Connections are confirmed on both sides in the settings page.
/// </summary>
public class PeerSyncService
{
    public const string PeerUrlHeader = "X-Ipam-Peer-Url";
    public const string PeerKeyHeader = "X-Ipam-Peer-Key";

    private static readonly TimeSpan SnapshotCacheTtl = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PeerHttpTimeout = TimeSpan.FromSeconds(4);

    private readonly IServiceProvider _services;
    private readonly IHttpClientFactory _http;
    private readonly ConcurrentDictionary<string, (DateTime At, PeerSnapshot? Snap)> _cache = new();

    private readonly ChangeNotifier _notifier;

    public PeerSyncService(IServiceProvider services, IHttpClientFactory http, ChangeNotifier notifier)
    {
        _services = services;
        _http = http;
        _notifier = notifier;
    }

    /// <summary>Normalizes a site URL: lowercase scheme/host, no trailing slash. IPv6 brackets kept.</summary>
    public static string NormalizeUrl(string url)
    {
        url = (url ?? "").Trim().TrimEnd('/');
        if (url == "") return url;
        var idx = url.IndexOf("://", StringComparison.Ordinal);
        if (idx < 0) return url.ToLowerInvariant();
        var scheme = url[..idx].ToLowerInvariant();
        var rest = url[(idx + 3)..];
        var slash = rest.IndexOf('/');
        var host = (slash < 0 ? rest : rest[..slash]).ToLowerInvariant();
        var path = slash < 0 ? "" : rest[slash..];
        return $"{scheme}://{host}{path}";
    }

    public async Task<Site> GetLocalSiteAsync()
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
        return await db.Sites.FirstAsync(s => s.IsLocal);
    }

    public async Task<List<Site>> GetSitesAsync()
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
        return await db.Sites.OrderBy(s => s.IsLocal ? 0 : 1).ThenBy(s => s.Name).ToListAsync();
    }

    /// <summary>Updates this site's own name / base URL (persisted in DB settings + Site row).</summary>
    public async Task UpdateLocalSiteAsync(string name, string url)
    {
        url = NormalizeUrl(url);
        if (url != "" && (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https")))
            throw new InvalidOperationException($"'{url}' is not a valid http(s) URL (IPv6: http://[fd00::10]:8080).");
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
        var settings = scope.ServiceProvider.GetRequiredService<IpamSettings>();
        var local = await db.Sites.FirstAsync(s => s.IsLocal);
        if (!string.IsNullOrWhiteSpace(name)) { local.Name = name.Trim(); settings.SiteName = local.Name; }
        if (url != "") { local.BaseUrl = url; settings.SiteUrl = url; }
        await SetAppSettingAsync(db, IpamSettings.KSiteName, settings.SiteName);
        await SetAppSettingAsync(db, IpamSettings.KSiteUrl, settings.SiteUrl);
        await db.SaveChangesAsync();
        _notifier.Notify();
    }

    private static async Task SetAppSettingAsync(IpamDbContext db, string key, string value)
    {
        var row = await db.AppSettings.FirstOrDefaultAsync(a => a.Key == key);
        if (row == null) db.AppSettings.Add(new AppSetting { Key = key, Value = value });
        else row.Value = value;
    }

    /// <summary>Registers a peer site (pending) and sends it a connection request.</summary>
    public async Task<Site> AddPeerAsync(string name, string url, string secret)
    {
        url = NormalizeUrl(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            throw new InvalidOperationException($"'{url}' is not a valid http(s) URL.");
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
        var local = await db.Sites.FirstAsync(s => s.IsLocal);
        if (NormalizeUrl(local.BaseUrl) == url)
            throw new InvalidOperationException("That is this site's own URL.");
        var peer = await db.Sites.FirstOrDefaultAsync(s => s.BaseUrl == url);
        if (peer == null)
        {
            peer = new Site { Name = name.Trim(), BaseUrl = url, Secret = secret, Status = Site.StatusPending, CreatedAt = DateTime.UtcNow };
            db.Sites.Add(peer);
        }
        else
        {
            peer.Name = name.Trim();
            peer.Secret = secret;
            if (peer.Status != Site.StatusConfirmed) peer.Status = Site.StatusPending;
        }
        await db.SaveChangesAsync();
        // tell the peer about us (it will list us as a pending incoming connection)
        try
        {
            var client = CreateClient(peer);
            await client.PostAsJsonAsync($"{peer.BaseUrl}/api/peer/request",
                new PeerRequest(local.Name, NormalizeUrl(local.BaseUrl), secret));
        }
        catch { /* peer may be offline; it can still confirm later from its settings page */ }
        _notifier.Notify();
        return peer;
    }

    /// <summary>Confirms a pending peer (from this side's settings page) and notifies the peer.</summary>
    public async Task ConfirmPeerAsync(int siteId)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
        var peer = await db.Sites.FirstOrDefaultAsync(s => s.Id == siteId && !s.IsLocal)
            ?? throw new InvalidOperationException("Peer site not found.");
        peer.Status = Site.StatusConfirmed;
        await db.SaveChangesAsync();
        var local = await db.Sites.FirstAsync(s => s.IsLocal);
        try
        {
            var client = CreateClient(peer);
            await client.PostAsJsonAsync($"{peer.BaseUrl}/api/peer/accept",
                new PeerAccept(NormalizeUrl(local.BaseUrl), peer.Secret));
        }
        catch { /* initiator may already be confirmed or offline; not fatal */ }
        _cache.TryRemove(peer.BaseUrl, out _);
        _notifier.Notify();
    }

    public async Task RemovePeerAsync(int siteId)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
        var peer = await db.Sites.FirstOrDefaultAsync(s => s.Id == siteId && !s.IsLocal)
            ?? throw new InvalidOperationException("Peer site not found.");
        db.Sites.Remove(peer);
        await db.SaveChangesAsync();
        _cache.TryRemove(peer.BaseUrl, out _);
        _notifier.Notify();
    }

    /// <summary>Fetches a peer's snapshot (cached briefly). Null when unreachable.</summary>
    public async Task<PeerSnapshot?> FetchSnapshotAsync(Site peer)
    {
        if (_cache.TryGetValue(peer.BaseUrl, out var c) && DateTime.UtcNow - c.At < SnapshotCacheTtl)
            return c.Snap;
        try
        {
            var client = CreateClient(peer);
            var local = await GetLocalSiteAsync();
            var snap = await client.GetFromJsonAsync<PeerSnapshot>($"{peer.BaseUrl}/api/peer/snapshot");
            _cache[peer.BaseUrl] = (DateTime.UtcNow, snap);
            return snap;
        }
        catch
        {
            _cache[peer.BaseUrl] = (DateTime.UtcNow, null);
            return null;
        }
    }

    /// <summary>Snapshots of all confirmed peers (unreachable peers are skipped).</summary>
    public async Task<List<(Site Site, PeerSnapshot? Snap)>> FetchAllAsync()
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
        var peers = await db.Sites.Where(s => !s.IsLocal && s.Status == Site.StatusConfirmed).ToListAsync();
        var result = new List<(Site, PeerSnapshot?)>();
        foreach (var p in peers)
            result.Add((p, await FetchSnapshotAsync(p)));
        return result;
    }

    /// <summary>Peer authentication: caller presents its URL + the shared key.</summary>
    public static bool IsPeerAuthed(HttpRequest req, IpamDbContext db)
    {
        var url = NormalizeUrl(req.Headers[PeerUrlHeader].ToString());
        var key = req.Headers[PeerKeyHeader].ToString();
        if (url == "" || key == "") return false;
        return db.Sites.Any(s => !s.IsLocal && s.BaseUrl == url && s.Secret == key && s.Status == Site.StatusConfirmed);
    }

    private HttpClient CreateClient(Site peer)
    {
        var client = _http.CreateClient("ipam-peer");
        client.Timeout = PeerHttpTimeout;
        var local = GetLocalSiteAsync().GetAwaiter().GetResult();
        client.DefaultRequestHeaders.Add(PeerUrlHeader, NormalizeUrl(local.BaseUrl));
        client.DefaultRequestHeaders.Add(PeerKeyHeader, peer.Secret);
        return client;
    }

    // ---- fan-out of local edits to all confirmed peers (best effort) ----

    private async Task PostToPeersAsync(string path, object body)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
        var peers = await db.Sites.Where(s => !s.IsLocal && s.Status == Site.StatusConfirmed).ToListAsync();
        var local = await db.Sites.FirstAsync(s => s.IsLocal);
        foreach (var peer in peers)
        {
            try
            {
                var client = _http.CreateClient("ipam-peer");
                client.Timeout = PeerHttpTimeout;
                client.DefaultRequestHeaders.Add(PeerUrlHeader, NormalizeUrl(local.BaseUrl));
                client.DefaultRequestHeaders.Add(PeerKeyHeader, peer.Secret);
                var response = await client.PostAsJsonAsync($"{peer.BaseUrl}{path}", body);
                if (response.IsSuccessStatusCode)
                    _cache.TryRemove(peer.BaseUrl, out _);
            }
            catch { }
        }
    }

    public Task FanOutDeviceUpdateAsync(string mac, string? name, bool? hidden) =>
        PostToPeersAsync("/api/peer/device/update", new PeerDeviceUpdate(mac, name, hidden));

    public Task FanOutDeleteAsync(string mac) =>
        PostToPeersAsync("/api/peer/device/delete", new { Mac = mac });

    public Task FanOutIpAddAsync(string mac, string ip) =>
        PostToPeersAsync("/api/peer/device/ip/add", new PeerIpChange(mac, ip));

    public Task FanOutIpRemoveAsync(string ip) =>
        PostToPeersAsync("/api/peer/device/ip/remove", new { Ip = ip });

    public Task FanOutMergeAsync(string groupKey, List<string> macs, string? name) =>
        PostToPeersAsync("/api/peer/device/merge", new PeerMerge(groupKey, macs, name));

    public Task FanOutSplitAsync(string mac, string groupKey) =>
        PostToPeersAsync("/api/peer/device/split", new PeerSplit(mac, groupKey));

    public Task FanOutUnclaimedHideAsync(string ip, bool hidden) =>
        PostToPeersAsync("/api/peer/unclaimed/hide", new PeerUnclaimedHide(ip, hidden));
}
