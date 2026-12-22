using Ipam.Data;
using Microsoft.EntityFrameworkCore;

namespace Ipam.Services;

/// <summary>
/// Peer-to-peer HTTP API (authenticated by the per-pair shared key, not the admin login).
/// Used for connection handshakes and for syncing snapshots / applying remote edits.
/// </summary>
public static class PeerApi
{
    public static void MapPeerEndpoints(this WebApplication app)
    {
        // Handshake: a peer introduces itself. Creates a pending incoming row (or matches an
        // existing one). No auth — the shared secret is stored with the pending row and must be
        // confirmed from this side's settings page before any data is exchanged.
        app.MapPost("/api/peer/request", async (HttpContext ctx) =>
        {
            var req = await ctx.Request.ReadFromJsonAsync<PeerRequest>();
            if (req == null || string.IsNullOrWhiteSpace(req.Url) || string.IsNullOrWhiteSpace(req.Secret) || string.IsNullOrWhiteSpace(req.Version))
                return Results.BadRequest(new { error = "name, url, secret and version are required" });
            if (!AppVersion.Matches(req.Version)) return VersionMismatch(req.Version);
            using var scope = ctx.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            var url = PeerSyncService.NormalizeUrl(req.Url);
            var local = await db.Sites.FirstAsync(s => s.IsLocal);
            var peer = await db.Sites.FirstOrDefaultAsync(s => s.BaseUrl == url);
            if (peer == null)
            {
                db.Sites.Add(new Site
                {
                    Name = string.IsNullOrWhiteSpace(req.Name) ? url : req.Name.Trim(),
                    BaseUrl = url,
                    Secret = req.Secret,
                    Status = Site.StatusPending,
                    CreatedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }
            else if (peer.Secret == req.Secret && peer.Status == Site.StatusConfirmed)
            {
                // already connected — nothing to do
            }
            else if (peer.Secret != req.Secret)
            {
                return Results.Unauthorized();
            }
            return Results.Ok(new PeerHandshakeResponse(local.Name, PeerSyncService.NormalizeUrl(local.BaseUrl), AppVersion.Current));
        });

        // The confirming side tells the initiator "accepted"; if url+key match a row, confirm it.
        app.MapPost("/api/peer/accept", async (HttpContext ctx) =>
        {
            var req = await ctx.Request.ReadFromJsonAsync<PeerAccept>();
            if (req == null || string.IsNullOrWhiteSpace(req.Version)) return Results.BadRequest();
            using var scope = ctx.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            var peer = await db.Sites.FirstOrDefaultAsync(s => s.BaseUrl == PeerSyncService.NormalizeUrl(req.Url));
            if (peer == null || peer.Secret != req.Key) return Results.Unauthorized();
            if (!AppVersion.Matches(req.Version)) return VersionMismatch(req.Version);
            peer.Status = Site.StatusConfirmed;
            await db.SaveChangesAsync();
            var local = await db.Sites.FirstAsync(s => s.IsLocal);
            return Results.Ok(new PeerHandshakeResponse(local.Name, PeerSyncService.NormalizeUrl(local.BaseUrl), AppVersion.Current));
        });

        // Full snapshot for the merged UI. Peer-key auth required.
        app.MapGet("/api/peer/snapshot", async (HttpContext ctx) =>
        {
            using var scope = ctx.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            if (AuthenticatePeer(ctx.Request, db) is { } authError) return authError;
            var local = await db.Sites.FirstAsync(s => s.IsLocal);
            var settings = scope.ServiceProvider.GetRequiredService<IpamSettings>();
            var subnets = await db.Subnets.AsNoTracking()
                .Select(s => new RemoteSubnetDto(s.Id, s.Name, s.Network)).ToListAsync();
            var devices = await db.Devices.AsNoTracking()
                .Include(d => d.IpAddresses.Where(i => !i.OwnerDeleted)).ThenInclude(i => i.Subnet)
                .Where(d => !d.IsDeleted).ToListAsync();
            bool Online(DateTime? t) => t.HasValue && DateTime.UtcNow - t.Value <= TimeSpan.FromSeconds(settings.OnlineWindowSeconds);
            // one entry per logical device: rows sharing a GroupKey (merged multi-MAC device)
            // are sent as one device with all their MACs; ungrouped rows stand alone
            var devDtos = devices
                .GroupBy(d => d.GroupKey ?? ("mac:" + d.Mac))
                .Select(g =>
                {
                    var first = g.OrderBy(d => d.Id).First();
                    return new RemoteDeviceDto(
                        first.Mac,
                        g.Select(d => d.Name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)),
                        g.Any(d => d.IsHidden),
                        g.Select(d => d.LastSeenAt).Where(v => v.HasValue).OrderByDescending(v => v).FirstOrDefault(),
                        g.SelectMany(d => d.IpAddresses.Select(i => new RemoteIpDto(
                            i.Id, i.IpAddress, i.Subnet?.Network, Online(i.LastSeenAt),
                            i.LastSeenAt, i.OpenPorts, i.Source.ToString(), d.Mac))).ToList(),
                        g.Select(d => d.Mac).ToList(),
                        g.Key.StartsWith("mac:") ? null : g.Key);
                }).ToList();
            // unclaimed online IPs of this site (in its subnets, not owned, not hidden here)
            var onlineJson = (await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(a => a.Key == DiscoveryCoordinator.LastOnlineKey))?.Value;
            var hiddenJson = (await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(a => a.Key == DeviceService.HiddenUnclaimedKey))?.Value;
            var online = string.IsNullOrEmpty(onlineJson) ? new List<string>()
                : System.Text.Json.JsonSerializer.Deserialize<List<string>>(onlineJson) ?? new List<string>();
            var hiddenSet = string.IsNullOrEmpty(hiddenJson) ? new HashSet<string>()
                : new HashSet<string>(System.Text.Json.JsonSerializer.Deserialize<List<string>>(hiddenJson) ?? new List<string>());
            var owned = await db.DeviceIpAddresses.AsNoTracking().Where(i => !i.OwnerDeleted)
                .Select(i => i.IpAddress).ToHashSetAsync();
            var unclaimed = online
                .Where(ip => subnets.Any(s => IpNet.Contains(s.Network, ip)) && !owned.Contains(ip) && !hiddenSet.Contains(ip))
                .OrderBy(IpNet.ToUint)
                .ToList();
            return Results.Ok(new PeerSnapshot(local.Name, PeerSyncService.NormalizeUrl(local.BaseUrl), AppVersion.Current, subnets, devDtos, unclaimed));
        });

        // Remote edit fan-out endpoints: apply locally if we have the device/IP.
        app.MapPost("/api/peer/device/update", async (HttpContext ctx) =>
        {
            using var scope = ctx.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            if (AuthenticatePeer(ctx.Request, db) is { } authError) return authError;
            var req = await ctx.Request.ReadFromJsonAsync<PeerDeviceUpdate>();
            if (req == null) return Results.BadRequest();
            var dev = await db.Devices.Include(d => d.IpAddresses).FirstOrDefaultAsync(d => d.Mac == req.Mac && !d.IsDeleted);
            if (dev == null) return Results.Ok(new { applied = false });
            if (req.Name != null) dev.Name = string.IsNullOrWhiteSpace(req.Name) ? null : req.Name.Trim();
            if (req.IsHidden != null) dev.IsHidden = req.IsHidden.Value;
            await db.SaveChangesAsync();
            return Results.Ok(new { applied = true });
        });

        app.MapPost("/api/peer/device/delete", async (HttpContext ctx) =>
        {
            using var scope = ctx.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            if (AuthenticatePeer(ctx.Request, db) is { } authError) return authError;
            var req = await ctx.Request.ReadFromJsonAsync<PeerMacOnly>();
            if (req == null) return Results.BadRequest();
            var settings = scope.ServiceProvider.GetRequiredService<IpamSettings>();
            var dev = await db.Devices.Include(d => d.IpAddresses).FirstOrDefaultAsync(d => d.Mac == req.Mac && !d.IsDeleted);
            if (dev == null) return Results.Ok(new { applied = false });
            var online = dev.IpAddresses.Any(i => i.LastSeenAt.HasValue
                && DateTime.UtcNow - i.LastSeenAt.Value <= TimeSpan.FromSeconds(settings.OnlineWindowSeconds));
            if (online) return Results.Ok(new { applied = false, reason = "online" });
            dev.IsDeleted = true;
            dev.DeletedAt = DateTime.UtcNow;
            foreach (var ip in dev.IpAddresses) ip.OwnerDeleted = true;
            await db.SaveChangesAsync();
            return Results.Ok(new { applied = true });
        });

        app.MapPost("/api/peer/device/ip/add", async (HttpContext ctx) =>
        {
            using var scope = ctx.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            if (AuthenticatePeer(ctx.Request, db) is { } authError) return authError;
            var svc = scope.ServiceProvider.GetRequiredService<DeviceService>();
            var req = await ctx.Request.ReadFromJsonAsync<PeerIpChange>();
            if (req == null) return Results.BadRequest();
            var dev = await db.Devices.FirstOrDefaultAsync(d => d.Mac == req.Mac && !d.IsDeleted);
            if (dev == null) return Results.Ok(new { applied = false });
            try { await svc.AddIpAsync(dev.Id, req.Ip); return Results.Ok(new { applied = true }); }
            catch (Exception ex) { return Results.Ok(new { applied = false, reason = ex.Message }); }
        });

        app.MapPost("/api/peer/device/ip/remove", async (HttpContext ctx) =>
        {
            using var scope = ctx.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            if (AuthenticatePeer(ctx.Request, db) is { } authError) return authError;
            var req = await ctx.Request.ReadFromJsonAsync<PeerIpOnly>();
            if (req == null) return Results.BadRequest();
            var row = await db.DeviceIpAddresses.FirstOrDefaultAsync(i => i.IpAddress == req.Ip && !i.OwnerDeleted);
            if (row == null) return Results.Ok(new { applied = false });
            db.DeviceIpAddresses.Remove(row);
            await db.SaveChangesAsync();
            return Results.Ok(new { applied = true });
        });

        // Merge fan-out: group the listed MACs under the given GroupKey (only MACs known here).
        app.MapPost("/api/peer/device/merge", async (HttpContext ctx) =>
        {
            using var scope = ctx.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            if (AuthenticatePeer(ctx.Request, db) is { } authError) return authError;
            var req = await ctx.Request.ReadFromJsonAsync<PeerMerge>();
            if (req == null || string.IsNullOrWhiteSpace(req.GroupKey) || req.Macs == null || req.Macs.Count == 0)
                return Results.BadRequest();
            var rows = await db.Devices.Where(d => req.Macs.Contains(d.Mac) && !d.IsDeleted).ToListAsync();
            foreach (var row in rows)
            {
                row.GroupKey = req.GroupKey;
                if (req.Name != null) row.Name = string.IsNullOrWhiteSpace(req.Name) ? null : req.Name.Trim();
            }
            await db.SaveChangesAsync();
            return Results.Ok(new { applied = rows.Count });
        });

        // Hide/show an unclaimed online IP on this site (fan-out from another site).
        app.MapPost("/api/peer/unclaimed/hide", async (HttpContext ctx) =>
        {
            using var scope = ctx.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            if (AuthenticatePeer(ctx.Request, db) is { } authError) return authError;
            var req = await ctx.Request.ReadFromJsonAsync<PeerUnclaimedHide>();
            if (req == null) return Results.BadRequest();
            var svc = scope.ServiceProvider.GetRequiredService<DeviceService>();
            await svc.SetUnclaimedHiddenLocalAsync(req.Ip, req.Hidden); // local only — no re-fan-out
            return Results.Ok(new { ok = true });
        });

        // Split fan-out: take one MAC back out of its group.
        app.MapPost("/api/peer/device/split", async (HttpContext ctx) =>
        {
            using var scope = ctx.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            if (AuthenticatePeer(ctx.Request, db) is { } authError) return authError;
            var req = await ctx.Request.ReadFromJsonAsync<PeerSplit>();
            if (req == null) return Results.BadRequest();
            var row = await db.Devices.FirstOrDefaultAsync(d => d.Mac == req.Mac);
            if (row == null) return Results.Ok(new { applied = false });
            if (row.GroupKey != req.GroupKey) return Results.Ok(new { applied = false });
            row.GroupKey = null;
            await db.SaveChangesAsync();
            return Results.Ok(new { applied = true });
        });
    }

    private static IResult? AuthenticatePeer(HttpRequest req, IpamDbContext db)
    {
        if (!PeerSyncService.IsPeerAuthed(req, db)) return Results.Unauthorized();
        var version = req.Headers[PeerSyncService.PeerVersionHeader].ToString();
        return AppVersion.Matches(version) ? null : VersionMismatch(version);
    }

    private static IResult VersionMismatch(string? peerVersion) =>
        Results.Json(
            new PeerErrorResponse(AppVersion.MismatchMessage(peerVersion), AppVersion.Current, peerVersion),
            statusCode: StatusCodes.Status409Conflict);

    public record PeerMacOnly(string Mac);
    public record PeerIpOnly(string Ip);
}
