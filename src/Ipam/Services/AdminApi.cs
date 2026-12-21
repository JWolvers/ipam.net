namespace Ipam.Services;

/// <summary>
/// HTTP endpoints: admin login/logout pages (plain HTML form posts) plus a small
/// cookie-protected JSON API (used by scripts/tests and the "scan now" flow).
/// Every /admin/api/* handler is wrapped in <see cref="AdminAuth.AdminOnly"/> so the
/// sensitive calls run only in the positive branch of the auth check.
/// </summary>
public static class AdminApi
{
    public record SubnetInput(string Name, string Network);
    public record SettingInput(string Key, string Value);
    public record MergeInput(string MacA, string MacB, List<string>? Macs = null);
    public record SplitInput(string Mac);

    public static void MapAdminEndpoints(this WebApplication app)
    {
        app.MapGet("/login", (HttpContext ctx, IpamSettings settings) =>
        {
            if (AdminAuth.IsAuthed(ctx.Request, settings))
                return Results.Redirect("/config");

            var error = ctx.Request.Query["error"] == "1"
                ? "<p class='alert'>Wrong password.</p>"
                : "";
            return Results.Content(
                "<!DOCTYPE html><html><head><meta charset='utf-8'><link rel='stylesheet' href='/app.css'><title>IPAM sign in</title></head>" +
                "<body class='login'><form method='post' action='/login'><h1>IPAM admin</h1>" + error +
                "<input type='password' name='password' placeholder='Admin password' autofocus required>" +
                "<button class='btn primary' type='submit'>Sign in</button></form></body></html>",
                "text/html");
        });

        app.MapPost("/login", async (HttpContext ctx, IpamSettings settings) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            if (form["password"] == settings.AdminPassword)
            {
                AdminAuth.SignIn(ctx, settings);
                return Results.Redirect("/config");
            }
            return Results.Redirect("/login?error=1");
        });

        app.MapGet("/logout", (HttpContext ctx) =>
        {
            AdminAuth.SignOut(ctx);
            return Results.Redirect("/");
        });

        app.MapPost("/admin/api/subnets", (HttpContext ctx, IpamSettings settings) =>
            AdminAuth.AdminOnly(ctx, settings, async () =>
            {
                var body = await ctx.Request.ReadFromJsonAsync<SubnetInput>();
                if (body == null) return Results.BadRequest(new { error = "Invalid body." });
                try
                {
                    using var scope = ctx.RequestServices.CreateScope();
                    var svc = scope.ServiceProvider.GetRequiredService<DeviceService>();
                    var subnet = await svc.AddSubnetAsync(body.Name, body.Network);
                    return Results.Ok(new { subnet.Id, subnet.Name, subnet.Network });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }));

        app.MapDelete("/admin/api/subnets/{id:int}", (HttpContext ctx, int id, IpamSettings settings) =>
            AdminAuth.AdminOnly(ctx, settings, async () =>
            {
                try
                {
                    using var scope = ctx.RequestServices.CreateScope();
                    var svc = scope.ServiceProvider.GetRequiredService<DeviceService>();
                    await svc.RemoveSubnetAsync(id);
                    return Results.Ok(new { ok = true });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }));

        app.MapGet("/admin/api/sites", (HttpContext ctx, IpamSettings settings) =>
            AdminAuth.AdminOnly(ctx, settings, async () =>
            {
                var peers = ctx.RequestServices.GetRequiredService<PeerSyncService>();
                return Results.Ok(await peers.GetSitesAsync());
            }));

        app.MapPost("/admin/api/sites", (HttpContext ctx, IpamSettings settings) =>
            AdminAuth.AdminOnly(ctx, settings, async () =>
            {
                var body = await ctx.Request.ReadFromJsonAsync<PeerRequest>();
                if (body == null) return Results.BadRequest(new { error = "Invalid body." });
                try
                {
                    var peers = ctx.RequestServices.GetRequiredService<PeerSyncService>();
                    var site = await peers.AddPeerAsync(body.Name, body.Url, body.Secret);
                    return Results.Ok(site);
                }
                catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
            }));

        app.MapPost("/admin/api/sites/{id:int}/confirm", (HttpContext ctx, int id, IpamSettings settings) =>
            AdminAuth.AdminOnly(ctx, settings, async () =>
            {
                try
                {
                    var peers = ctx.RequestServices.GetRequiredService<PeerSyncService>();
                    await peers.ConfirmPeerAsync(id);
                    return Results.Ok(new { ok = true });
                }
                catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
            }));

        app.MapDelete("/admin/api/sites/{id:int}", (HttpContext ctx, int id, IpamSettings settings) =>
            AdminAuth.AdminOnly(ctx, settings, async () =>
            {
                try
                {
                    var peers = ctx.RequestServices.GetRequiredService<PeerSyncService>();
                    await peers.RemovePeerAsync(id);
                    return Results.Ok(new { ok = true });
                }
                catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
            }));

        // DB-backed settings (edited on the Configuration page). Secrets (admin password,
        // cookie-signing secret) are write-only: never returned by this endpoint.
        app.MapGet("/admin/api/settings", (HttpContext ctx, IpamSettings settings) =>
            AdminAuth.AdminOnly(ctx, settings, async () =>
            {
                using var scope = ctx.RequestServices.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<Ipam.Data.IpamDbContext>();
                var all = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
                    db.AppSettings.Where(a => a.Key != IpamSettings.KAdminSecret
                                           && a.Key != IpamSettings.KAdminPassword));
                return Results.Ok(all.ToDictionary(a => a.Key, a => a.Value));
            }));

        app.MapPost("/admin/api/settings", (HttpContext ctx, IpamSettings settings) =>
            AdminAuth.AdminOnly(ctx, settings, async () =>
            {
                var body = await ctx.Request.ReadFromJsonAsync<SettingInput>();
                if (body == null || string.IsNullOrWhiteSpace(body.Key)) return Results.BadRequest(new { error = "Invalid body." });
                if (body.Key is IpamSettings.KAdminSecret or IpamSettings.KAdminPassword)
                    return Results.BadRequest(new { error = "Secrets are managed on the Configuration page, not via the API." });
                try
                {
                    using var scope = ctx.RequestServices.CreateScope();
                    var svc = scope.ServiceProvider.GetRequiredService<DeviceService>();
                    await svc.SetSettingAsync(body.Key, body.Value);
                    await svc.ApplyDbSettingsAsync();
                    return Results.Ok(new { ok = true });
                }
                catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
            }));

        // Merge two devices (by MAC) into one multi-MAC device; synced to all peer sites.
        app.MapPost("/admin/api/devices/merge", (HttpContext ctx, IpamSettings settings) =>
            AdminAuth.AdminOnly(ctx, settings, async () =>
            {
                var body = await ctx.Request.ReadFromJsonAsync<MergeInput>();
                if (body == null) return Results.BadRequest(new { error = "Invalid body." });
                try
                {
                    var svc = ctx.RequestServices.GetRequiredService<DeviceService>();
                    if (body.Macs != null && body.Macs.Count > 0)
                        await svc.MergeByMacsAsync(body.MacA, body.Macs);
                    else
                        await svc.MergeByMacAsync(body.MacA, body.MacB);
                    return Results.Ok(new { ok = true });
                }
                catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
            }));

        // Split one MAC back out of a merged device; synced to all peer sites.
        app.MapPost("/admin/api/devices/split", (HttpContext ctx, IpamSettings settings) =>
            AdminAuth.AdminOnly(ctx, settings, async () =>
            {
                var body = await ctx.Request.ReadFromJsonAsync<SplitInput>();
                if (body == null) return Results.BadRequest(new { error = "Invalid body." });
                try
                {
                    var svc = ctx.RequestServices.GetRequiredService<DeviceService>();
                    await svc.SplitByMacAsync(body.Mac);
                    return Results.Ok(new { ok = true });
                }
                catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
            }));

        app.MapPost("/admin/api/scan", (HttpContext ctx, IpamSettings settings) =>
            AdminAuth.AdminOnly(ctx, settings, async () =>
            {
                var coordinator = ctx.RequestServices.GetRequiredService<DiscoveryCoordinator>();
                try
                {
                    await coordinator.RunScanAsync(ctx.RequestAborted);
                    return Results.Ok(new
                    {
                        coordinator.Info.LastScanAt,
                        coordinator.Info.LastScanMs,
                        coordinator.Info.LastOnline
                    });
                }
                catch (Exception ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }));
    }
}
