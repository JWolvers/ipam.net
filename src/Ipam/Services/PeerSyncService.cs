using System.Collections.Concurrent;
using System.Net;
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
public record PeerSnapshot(string SiteName, string SiteUrl, string Version, List<RemoteSubnetDto> Subnets, List<RemoteDeviceDto> Devices,
    List<string>? UnclaimedIps = null); // online IPs in this site's subnets, not owned by any device, not hidden there

public record PeerRequest(string Name, string Url, string Secret, string Version);
public record PeerAccept(string Url, string Key, string Version);
public record PeerHandshakeResponse(string Name, string Url, string Version);
public record PeerErrorResponse(string Error, string LocalVersion, string? PeerVersion);

public enum PeerHealthKind
{
    Unreachable,
    VersionMismatch,
    Error
}

public record PeerHealth(string SiteName, string SiteUrl, PeerHealthKind Kind, string Message)
{
    public string ShortMessage => Kind switch
    {
        PeerHealthKind.VersionMismatch => "version mismatch",
        PeerHealthKind.Unreachable => "unreachable",
        _ => "connection error"
    };
}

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
    public const string PeerVersionHeader = "X-Ipam-Peer-Version";

    private static readonly TimeSpan SnapshotCacheTtl = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PeerHttpTimeout = TimeSpan.FromSeconds(4);

    private readonly IServiceProvider _services;
    private readonly IHttpClientFactory _http;
    private readonly ConcurrentDictionary<string, (DateTime At, PeerSnapshot? Snap)> _cache = new();
    private readonly ConcurrentDictionary<string, PeerHealth> _health = new();

    public event Action? HealthChanged;

    public PeerSyncService(IServiceProvider services, IHttpClientFactory http)
    {
        _services = services;
        _http = http;
    }

    public List<PeerHealth> GetHealthWarnings() =>
        _health.Values.OrderBy(h => h.SiteName).ThenBy(h => h.SiteUrl).ToList();

    public PeerHealth? GetHealth(string siteUrl) =>
        _health.TryGetValue(NormalizeUrl(siteUrl), out var health) ? health : null;

    public void SetHealth(string siteName, string siteUrl, PeerHealthKind kind, string message)
    {
        var url = NormalizeUrl(siteUrl);
        var health = new PeerHealth(string.IsNullOrWhiteSpace(siteName) ? url : siteName, url, kind, message);
        if (_health.TryGetValue(url, out var current) && current == health) return;
        _health[url] = health;
        HealthChanged?.Invoke();
    }

    public void ClearHealth(string siteUrl)
    {
        if (_health.TryRemove(NormalizeUrl(siteUrl), out _))
            HealthChanged?.Invoke();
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
    }

    private static async Task SetAppSettingAsync(IpamDbContext db, string key, string value)
    {
        var row = await db.AppSettings.FirstOrDefaultAsync(a => a.Key == key);
        if (row == null) db.AppSettings.Add(new AppSetting { Key = key, Value = value });
        else row.Value = value;
    }

    /// <summary>Registers a peer site (pending) and sends it a version-checked connection request.</summary>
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
        var existing = await db.Sites.FirstOrDefaultAsync(s => s.BaseUrl == url);
        var peer = existing ?? new Site
        {
            Name = name.Trim(),
            BaseUrl = url,
            Secret = secret,
            Status = Site.StatusPending,
            CreatedAt = DateTime.UtcNow
        };
        if (existing != null)
        {
            peer.Name = name.Trim();
            peer.Secret = secret;
            if (peer.Status != Site.StatusConfirmed) peer.Status = Site.StatusPending;
        }
        try
        {
            var client = CreateClient(peer);
            using var response = await client.PostAsJsonAsync($"{peer.BaseUrl}/api/peer/request",
                new PeerRequest(local.Name, NormalizeUrl(local.BaseUrl), secret, AppVersion.Current));
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(await RecordResponseError(peer, response));
            var handshake = await response.Content.ReadFromJsonAsync<PeerHandshakeResponse>();
            if (handshake == null || !AppVersion.Matches(handshake.Version))
            {
                var message = AppVersion.MismatchMessage(handshake?.Version);
                SetHealth(peer.Name, peer.BaseUrl, PeerHealthKind.VersionMismatch, message);
                throw new InvalidOperationException(message);
            }
            ClearHealth(peer.BaseUrl);
        }
        catch (InvalidOperationException) { throw; }
        catch (Exception ex)
        {
            SetHealthFromException(peer, ex);
            if (ex is not HttpRequestException and not OperationCanceledException) throw;
        }
        if (existing == null) db.Sites.Add(peer);
        await db.SaveChangesAsync();
        return peer;
    }

    /// <summary>Confirms a pending peer only after the peer accepts the same app version.</summary>
    public async Task ConfirmPeerAsync(int siteId)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
        var peer = await db.Sites.FirstOrDefaultAsync(s => s.Id == siteId && !s.IsLocal)
            ?? throw new InvalidOperationException("Peer site not found.");
        var local = await db.Sites.FirstAsync(s => s.IsLocal);
        try
        {
            var client = CreateClient(peer);
            using var response = await client.PostAsJsonAsync($"{peer.BaseUrl}/api/peer/accept",
                new PeerAccept(NormalizeUrl(local.BaseUrl), peer.Secret, AppVersion.Current));
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(await RecordResponseError(peer, response));
            var handshake = await response.Content.ReadFromJsonAsync<PeerHandshakeResponse>();
            if (handshake == null || !AppVersion.Matches(handshake.Version))
            {
                var message = AppVersion.MismatchMessage(handshake?.Version);
                SetHealth(peer.Name, peer.BaseUrl, PeerHealthKind.VersionMismatch, message);
                throw new InvalidOperationException(message);
            }
            peer.Status = Site.StatusConfirmed;
            await db.SaveChangesAsync();
            ClearHealth(peer.BaseUrl);
            _cache.TryRemove(peer.BaseUrl, out _);
        }
        catch (InvalidOperationException) { throw; }
        catch (Exception ex)
        {
            SetHealthFromException(peer, ex);
            throw new InvalidOperationException($"Could not confirm site '{peer.Name}': {ex.Message}", ex);
        }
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
        ClearHealth(peer.BaseUrl);
    }

    /// <summary>Fetches a peer's snapshot (cached briefly). Null when unreachable or incompatible.</summary>
    public async Task<PeerSnapshot?> FetchSnapshotAsync(Site peer)
    {
        if (_cache.TryGetValue(peer.BaseUrl, out var c) && DateTime.UtcNow - c.At < SnapshotCacheTtl)
            return c.Snap;
        try
        {
            var client = CreateClient(peer);
            using var response = await client.GetAsync($"{peer.BaseUrl}/api/peer/snapshot");
            if (!response.IsSuccessStatusCode)
            {
                await RecordResponseError(peer, response);
                _cache[peer.BaseUrl] = (DateTime.UtcNow, null);
                return null;
            }
            var snap = await response.Content.ReadFromJsonAsync<PeerSnapshot>();
            if (snap == null)
            {
                SetHealth(peer.Name, peer.BaseUrl, PeerHealthKind.Error, "The peer returned an empty snapshot.");
                _cache[peer.BaseUrl] = (DateTime.UtcNow, null);
                return null;
            }
            if (!AppVersion.Matches(snap.Version))
            {
                SetHealth(peer.Name, peer.BaseUrl, PeerHealthKind.VersionMismatch, AppVersion.MismatchMessage(snap.Version));
                _cache[peer.BaseUrl] = (DateTime.UtcNow, null);
                return null;
            }
            _cache[peer.BaseUrl] = (DateTime.UtcNow, snap);
            ClearHealth(peer.BaseUrl);
            return snap;
        }
        catch (Exception ex)
        {
            SetHealthFromException(peer, ex);
            _cache[peer.BaseUrl] = (DateTime.UtcNow, null);
            return null;
        }
    }

    /// <summary>Snapshots of all confirmed peers; failures are recorded as health warnings and skipped.</summary>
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

    public Task RefreshHealthAsync() => FetchAllAsync();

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
        client.DefaultRequestHeaders.Add(PeerVersionHeader, AppVersion.Current);
        return client;
    }

    private void SetHealthFromException(Site peer, Exception ex)
    {
        var unreachable = ex is HttpRequestException or OperationCanceledException;
        SetHealth(peer.Name, peer.BaseUrl,
            unreachable ? PeerHealthKind.Unreachable : PeerHealthKind.Error,
            unreachable ? $"Site is unreachable: {ex.Message}" : $"Peer request failed: {ex.Message}");
    }

    private async Task<string> RecordResponseError(Site peer, HttpResponseMessage response)
    {
        string? message = null;
        try
        {
            var error = await response.Content.ReadFromJsonAsync<PeerErrorResponse>();
            message = error?.Error;
        }
        catch { }
        if (string.IsNullOrWhiteSpace(message))
            message = $"Peer returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).";
        var kind = response.StatusCode == HttpStatusCode.Conflict
            ? PeerHealthKind.VersionMismatch
            : PeerHealthKind.Error;
        SetHealth(peer.Name, peer.BaseUrl, kind, message);
        return message;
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
                client.DefaultRequestHeaders.Add(PeerVersionHeader, AppVersion.Current);
                using var response = await client.PostAsJsonAsync($"{peer.BaseUrl}{path}", body);
                if (response.IsSuccessStatusCode)
                {
                    _cache.TryRemove(peer.BaseUrl, out _);
                    ClearHealth(peer.BaseUrl);
                }
                else
                {
                    await RecordResponseError(peer, response);
                }
            }
            catch (Exception ex) { SetHealthFromException(peer, ex); }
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
