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
            if (req == null || string.IsNullOrWhiteSpace(req.Url) || string.IsNullOrWhiteSpace(req.Secret))
                return Results.BadRequest(new { error = "name, url and secret are required" });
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
            return Results.Ok(new { name = local.Name, url = PeerSyncService.NormalizeUrl(local.BaseUrl) });
        });

        // The confirming side tells the initiator "accepted"; if url+key match a row, confirm it.
        app.MapPost("/api/peer/accept", async (HttpContext ctx) =>
        {
            var req = await ctx.Request.ReadFromJsonAsync<PeerAccept>();
            if (req == null) return Results.BadRequest();
            using var scope = ctx.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            var peer = await db.Sites.FirstOrDefaultAsync(s => s.BaseUrl == PeerSyncService.NormalizeUrl(req.Url));
            if (peer == null || peer.Secret != req.Key) return Results.Unauthorized();
            peer.Status = Site.StatusConfirmed;
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // Full snapshot for the merged UI. Peer-key auth required.
        app.MapGet("/api/peer/snapshot", async (HttpContext ctx) =>
        {
            using var scope = ctx.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            if (!PeerSyncService.IsPeerAuthed(ctx.Request, db)) return Results.Unauthorized();
            var local = await db.Sites.FirstAsync(s => s.IsLocal);
            var settings = scope.ServiceProvider.GetRequiredService<IpamSettings>();
            var subnets = await db.Subnets.Where(s => s.SiteId == local.Id).AsNoTracking()
                .Select(s => new RemoteSubnetDto(s.Id, s.Name, s.Network)).ToListAsync();
            var devices = await db.Devices.AsNoTracking()
                .Include(d => d.IpAddresses.Where(i => !i.OwnerDeleted)).ThenInclude(i => i.Subnet)
                .Where(d => !d.IsDeleted).ToListAsync();
            bool Online(DateTime? t) => t.HasValue && DateTime.UtcNow - t.Value <= TimeSpan.FromSeconds(settings.OnlineWindowSeconds);
            var devDtos = devices.Select(d => new RemoteDeviceDto(
                d.Mac, d.Name, d.IsHidden, d.LastSeenAt,
                d.IpAddresses.Select(i => new RemoteIpDto(
                    i.Id, i.IpAddress, i.Subnet?.Network, Online(i.LastSeenAt),
                    i.LastSeenAt, i.OpenPorts, i.VncPort, i.Source.ToString())).ToList())).ToList();
            return Results.Ok(new PeerSnapshot(local.Name, PeerSyncService.NormalizeUrl(local.BaseUrl), subnets, devDtos));
        });

        // Remote edit fan-out endpoints: apply locally if we have the device/IP.
        app.MapPost("/api/peer/device/update", async (HttpContext ctx) =>
        {
            using var scope = ctx.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            if (!PeerSyncService.IsPeerAuthed(ctx.Request, db)) return Results.Unauthorized();
            var req = await ctx.Request.ReadFromJsonAsync<PeerDeviceUpdate>();
            if (req == null) return Results.BadRequest();
            var dev = await db.Devices.Include(d => d.IpAddresses).FirstOrDefaultAsync(d => d.Mac == req.Mac && !d.IsDeleted);
            if (dev == null) return Results.Ok(new { applied = false });
            if (req.Name != null) dev.Name = string.IsNullOrWhiteSpace(req.Name) ? null : req.Name.Trim();
            if (req.IsHidden != null) dev.IsHidden = req.IsHidden.Value;
            if (req.VncPassword != null) dev.VncPassword = req.VncPassword;
            await db.SaveChangesAsync();
            return Results.Ok(new { applied = true });
        });

        app.MapPost("/api/peer/device/delete", async (HttpContext ctx) =>
        {
            using var scope = ctx.RequestServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
            if (!PeerSyncService.IsPeerAuthed(ctx.Request, db)) return Results.Unauthorized();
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
            if (!PeerSyncService.IsPeerAuthed(ctx.Request, db)) return Results.Unauthorized();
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
            if (!PeerSyncService.IsPeerAuthed(ctx.Request, db)) return Results.Unauthorized();
            var req = await ctx.Request.ReadFromJsonAsync<PeerIpOnly>();
            if (req == null) return Results.BadRequest();
            var local = await db.Sites.FirstAsync(s => s.IsLocal);
            var row = await db.DeviceIpAddresses.FirstOrDefaultAsync(i => i.IpAddress == req.Ip && i.SiteId == local.Id && !i.OwnerDeleted);
            if (row == null) return Results.Ok(new { applied = false });
            db.DeviceIpAddresses.Remove(row);
            await db.SaveChangesAsync();
            return Results.Ok(new { applied = true });
        });
    }

    public record PeerMacOnly(string Mac);
    public record PeerIpOnly(string Ip);
}
