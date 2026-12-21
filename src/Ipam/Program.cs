using System.Net.WebSockets;
using System.Net.Sockets;
using Ipam.Components;
using Ipam.Data;
using Ipam.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var settings = new IpamSettings
{
    DataPath = builder.Configuration["DATA_PATH"] ?? Path.Combine(builder.Environment.ContentRootPath, "ipam.db"),
    AdminPassword = builder.Configuration["ADMIN_PASSWORD"] ?? "admin",
    AdminSecret = builder.Configuration["ADMIN_SECRET"] ?? "ipam-dev-secret-change-me",
    PollIntervalSeconds = int.TryParse(builder.Configuration["POLL_INTERVAL_SECONDS"], out var p) && p >= 5 ? p : 30,
    OnlineWindowSeconds = int.TryParse(builder.Configuration["ONLINE_WINDOW_SECONDS"], out var w) && w > 0 ? w : 120,
    SiteName = builder.Configuration["SITE_NAME"] ?? "",
    SiteUrl = builder.Configuration["SITE_URL"] ?? "",
};
builder.Services.AddSingleton(settings);

var dbDir = Path.GetDirectoryName(Path.GetFullPath(settings.DataPath));
if (!string.IsNullOrEmpty(dbDir)) Directory.CreateDirectory(dbDir);

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddAntiforgery();
builder.Services.AddHttpContextAccessor();
builder.Services.AddDbContext<IpamDbContext>(o => o.UseSqlite($"Data Source={settings.DataPath}"));

builder.Services.AddScoped<DeviceService>();
builder.Services.AddScoped<AdminAuthState>();
builder.Services.AddSingleton<PingService>();
builder.Services.AddSingleton<ArpTableService>();
builder.Services.AddSingleton<OuiLookupService>();
builder.Services.AddSingleton<PortScanService>();
builder.Services.AddSingleton<VncScreenshotService>();
builder.Services.AddSingleton<DiscoveryCoordinator>();
builder.Services.AddHostedService<DiscoveryService>();
builder.Services.AddSingleton<PeerSyncService>();
builder.Services.AddHttpClient();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
    db.Database.EnsureCreated();
    // Lightweight schema upgrades for databases created by older versions.
    EnsureColumn(db, "Devices", "VncPassword", "TEXT NULL");
    EnsureColumn(db, "Devices", "GroupKey", "TEXT NULL");
    db.Database.ExecuteSqlRaw(
        "CREATE INDEX IF NOT EXISTS IX_Devices_GroupKey ON Devices(GroupKey);");
    EnsureColumn(db, "DeviceIpAddresses", "VncPort", "INTEGER NULL");
    EnsureColumn(db, "DeviceIpAddresses", "Thumbnail", "BLOB NULL");
    EnsureColumn(db, "DeviceIpAddresses", "ThumbnailAt", "TEXT NULL");
    EnsureColumn(db, "DeviceIpAddresses", "OpenPorts", "TEXT NULL");
    db.Database.ExecuteSqlRaw(
        "CREATE TABLE IF NOT EXISTS AppSettings (" +
        "Id INTEGER NOT NULL CONSTRAINT PK_AppSettings PRIMARY KEY AUTOINCREMENT, " +
        "Key TEXT NOT NULL, Value TEXT NOT NULL);");
    db.Database.ExecuteSqlRaw(
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_AppSettings_Key ON AppSettings(Key);");
    // Enforces "one IP on one active device" at the database level. This DB holds only
    // this site's own data, so this is exactly per-site uniqueness across sites.
    db.Database.ExecuteSqlRaw(
        "DROP INDEX IF EXISTS IX_DeviceIpAddresses_Ip_Site_Active;");
    db.Database.ExecuteSqlRaw(
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_DeviceIpAddresses_Ip_Active ON DeviceIpAddresses(IpAddress) WHERE OwnerDeleted = 0;");
    db.Database.ExecuteSqlRaw(
        "DROP INDEX IF EXISTS IX_Subnets_Network_Site;");
    db.Database.ExecuteSqlRaw(
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_Subnets_Network ON Subnets(Network);");
    // beta.13 briefly tagged rows with SiteId — drop those columns again (SQLite >= 3.35).
    try { db.Database.ExecuteSqlRaw("ALTER TABLE Subnets DROP COLUMN SiteId;"); } catch { }
    try { db.Database.ExecuteSqlRaw("ALTER TABLE DeviceIpAddresses DROP COLUMN SiteId;"); } catch { }

    // Multi-site: Sites table holds this site's identity (one IsLocal row) plus the peer
    // sites this instance can query / send updates to. Local devices, IPs and subnets are
    // NOT tagged with a site — everything in this DB is local by definition.
    db.Database.ExecuteSqlRaw(
        "CREATE TABLE IF NOT EXISTS Sites (" +
        "Id INTEGER NOT NULL CONSTRAINT PK_Sites PRIMARY KEY AUTOINCREMENT, " +
        "Name TEXT NOT NULL, BaseUrl TEXT NOT NULL, Secret TEXT NOT NULL, " +
        "IsLocal INTEGER NOT NULL, Status TEXT NOT NULL, CreatedAt TEXT NOT NULL);");
    db.Database.ExecuteSqlRaw(
        "CREATE UNIQUE INDEX IF NOT EXISTS IX_Sites_BaseUrl ON Sites(BaseUrl);");

    // All runtime settings live in the DB (AppSettings) and are edited on the
    // Configuration page. Env vars only seed initial values / act as overrides.
    // DB wins once set (the Configuration page owns these); env vars only seed the
    // very first run, so changing a setting on the page is never overridden at boot.
    string Seed(string key, string? envValue, string fallback)
    {
        var row = db.AppSettings.FirstOrDefault(a => a.Key == key);
        if (row != null && !string.IsNullOrEmpty(row.Value)) return row.Value;
        var v = !string.IsNullOrEmpty(envValue) ? envValue! : fallback;
        if (row == null) db.AppSettings.Add(new AppSetting { Key = key, Value = v });
        else row.Value = v;
        return v;
    }
    settings.AdminPassword = Seed(IpamSettings.KAdminPassword, builder.Configuration["ADMIN_PASSWORD"], "admin");
    settings.AdminSecret = Seed(IpamSettings.KAdminSecret, builder.Configuration["ADMIN_SECRET"],
        Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)));
    settings.PollIntervalSeconds = int.TryParse(Seed(IpamSettings.KPollInterval, builder.Configuration["POLL_INTERVAL_SECONDS"], "30"), out var pi) && pi >= 5 ? pi : 30;
    settings.OnlineWindowSeconds = int.TryParse(Seed(IpamSettings.KOnlineWindow, builder.Configuration["ONLINE_WINDOW_SECONDS"], "120"), out var ow) && ow > 0 ? ow : 120;
    settings.SiteName = Seed(IpamSettings.KSiteName, builder.Configuration["SITE_NAME"], Environment.MachineName);
    settings.SiteUrl = PeerSyncService.NormalizeUrl(Seed(IpamSettings.KSiteUrl, builder.Configuration["SITE_URL"],
        (builder.Configuration["ASPNETCORE_URLS"] ?? "http://localhost:8080").Split(';')[0]));
    db.SaveChanges();

    var localSite = db.Sites.FirstOrDefault(s => s.IsLocal);
    if (localSite == null)
    {
        localSite = new Site
        {
            Name = settings.SiteName,
            BaseUrl = settings.SiteUrl,
            Secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)),
            IsLocal = true,
            Status = Site.StatusConfirmed,
            CreatedAt = DateTime.UtcNow
        };
        db.Sites.Add(localSite);
    }
    else
    {
        localSite.Name = settings.SiteName;
        localSite.BaseUrl = settings.SiteUrl;
    }
    db.SaveChanges();
}

app.UseStaticFiles();
app.UseAntiforgery();
app.UseWebSockets();

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
// Serves wwwroot + _framework/blazor.web.js from the publish-time static web assets
// manifest — required for single-file publishes, where UseStaticFiles alone finds no files.
app.MapStaticAssets();
app.MapAdminEndpoints();
app.MapPeerEndpoints();

// VNC thumbnail image for a device IP.
app.MapGet("/thumbnail/{ipId:int}", async (int ipId, HttpContext ctx) =>
{
    using var scope = ctx.RequestServices.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
    var row = await db.DeviceIpAddresses.FirstOrDefaultAsync(i => i.Id == ipId);
    if (row?.Thumbnail == null) return Results.NotFound();
    return Results.File(row.Thumbnail, "image/png");
});

// Connection info for the noVNC console page (effective VNC password included).
app.MapGet("/api/vncinfo/{ipId:int}", async (int ipId, HttpContext ctx) =>
{
    using var scope = ctx.RequestServices.CreateScope();
    var svc = scope.ServiceProvider.GetRequiredService<DeviceService>();
    var info = await svc.GetVncConsoleInfoAsync(ipId);
    return info == null ? Results.NotFound() : Results.Ok(info);
});

// Capture a fresh VNC thumbnail immediately.
app.MapPost("/api/vnc/refresh/{ipId:int}", async (int ipId, HttpContext ctx) =>
{
    using var scope = ctx.RequestServices.CreateScope();
    var svc = scope.ServiceProvider.GetRequiredService<DeviceService>();
    var ok = await svc.RefreshThumbnailAsync(ipId);
    return Results.Ok(new { ok });
});

// WebSocket <-> TCP bridge so noVNC (in the browser) can speak RFB to the device's VNC server.
// Only IPs that belong to a known (non-deleted) device are allowed.
app.Map("/ws/vnc", async (HttpContext ctx) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest || !int.TryParse(ctx.Request.Query["ipId"], out var ipId))
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    string ip;
    int port;
    using (var scope = ctx.RequestServices.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
        var row = await db.DeviceIpAddresses.Include(i => i.Device).FirstOrDefaultAsync(i => i.Id == ipId);
        if (row == null || row.Device.IsDeleted)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        ip = row.IpAddress;
        port = row.VncPort ?? 5900;
    }

    var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    using var tcp = new TcpClient();
    try
    {
        await tcp.ConnectAsync(ip, port, ctx.RequestAborted);
    }
    catch
    {
        await ws.CloseAsync(WebSocketCloseStatus.InternalServerError, "cannot reach VNC server", CancellationToken.None);
        return;
    }

    var stream = tcp.GetStream();
    var ct = ctx.RequestAborted;
    var toDevice = PumpWsToStream(ws, stream, ct);
    var toBrowser = PumpStreamToWs(stream, ws, ct);
    await Task.WhenAny(toDevice, toBrowser);
    try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None); } catch { }
});

app.Run();

#pragma warning disable EF1002 // table/column names are hardcoded constants, not user input
static void EnsureColumn(IpamDbContext db, string table, string column, string type)
{
    var cols = db.Database
        .SqlQueryRaw<string>($"SELECT name AS Value FROM pragma_table_info('{table}')")
        .ToList();
    if (!cols.Contains(column))
        db.Database.ExecuteSqlRaw($"ALTER TABLE {table} ADD COLUMN {column} {type};");
}
#pragma warning restore EF1002

static async Task PumpWsToStream(WebSocket ws, NetworkStream stream, CancellationToken ct)
{
    var buf = new byte[16384];
    while (true)
    {
        var res = await ws.ReceiveAsync(buf, ct);
        if (res.MessageType == WebSocketMessageType.Close) return;
        await stream.WriteAsync(buf.AsMemory(0, res.Count), ct);
    }
}

static async Task PumpStreamToWs(NetworkStream stream, WebSocket ws, CancellationToken ct)
{
    var buf = new byte[16384];
    while (true)
    {
        int n = await stream.ReadAsync(buf, ct);
        if (n == 0) return;
        await ws.SendAsync(buf.AsMemory(0, n), WebSocketMessageType.Binary, true, ct);
    }
}
