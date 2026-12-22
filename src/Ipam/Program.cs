using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Renci.SshNet;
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
builder.Services.AddScoped<UiState>();
builder.Services.AddSingleton<PingService>();
builder.Services.AddSingleton<ArpTableService>();
builder.Services.AddSingleton<OuiLookupService>();
builder.Services.AddSingleton<PortScanService>();
builder.Services.AddSingleton<DiscoveryCoordinator>();
builder.Services.AddHostedService<DiscoveryService>();
builder.Services.AddSingleton<PeerSyncService>();
builder.Services.AddSingleton<ChangeNotifier>();
builder.Services.AddHttpClient();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<IpamDbContext>();
    db.Database.EnsureCreated();
    // Lightweight schema upgrades for databases created by older versions.
    EnsureColumn(db, "Devices", "GroupKey", "TEXT NULL");
    db.Database.ExecuteSqlRaw(
        "CREATE INDEX IF NOT EXISTS IX_Devices_GroupKey ON Devices(GroupKey);");
    EnsureColumn(db, "DeviceIpAddresses", "OpenPorts", "TEXT NULL");
    EnsureColumn(db, "DeviceIpAddresses", "Hostname", "TEXT NULL");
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
    // VNC feature removed (beta.22) — passwords/thumbnails are not stored anymore.
    try { db.Database.ExecuteSqlRaw("ALTER TABLE Devices DROP COLUMN VncPassword;"); } catch { }
    try { db.Database.ExecuteSqlRaw("ALTER TABLE DeviceIpAddresses DROP COLUMN VncPort;"); } catch { }
    try { db.Database.ExecuteSqlRaw("ALTER TABLE DeviceIpAddresses DROP COLUMN Thumbnail;"); } catch { }
    try { db.Database.ExecuteSqlRaw("ALTER TABLE DeviceIpAddresses DROP COLUMN ThumbnailAt;"); } catch { }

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

// WebSocket <-> TCP bridge so noVNC (in the browser) can speak RFB to the device's VNC server.
// The VNC password is typed in the browser and used only there for the RFB handshake;
// this bridge only pipes bytes. Only IPs of known (non-deleted) devices are allowed.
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
        var svc = scope.ServiceProvider.GetRequiredService<DeviceService>();
        var t = await svc.GetConsoleTargetAsync(ipId, "vnc");
        if (t == null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        ip = t.IpAddress;
        port = t.Port;
    }

    var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    using var tcp = new TcpClient();
    try
    {
        await tcp.ConnectAsync(ip, port, ctx.RequestAborted);
    }
    catch
    {
        try { await ws.CloseAsync(WebSocketCloseStatus.InternalServerError, "cannot reach VNC server", CancellationToken.None); } catch { }
        return;
    }

    var stream = tcp.GetStream();
    var ct = ctx.RequestAborted;
    var toDevice = PumpWsToStream(ws, stream, ct);
    var toBrowser = PumpStreamToWs(stream, ws, ct);
    await Task.WhenAny(toDevice, toBrowser);
    try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None); } catch { }
});

// WebSocket <-> SSH bridge so xterm.js (in the browser) can open a terminal on the device.
// The first websocket message is JSON credentials {username,password,privateKey,cols,rows}.
// Credentials are used in-memory for this live session only and are never persisted server-side.
app.Map("/ws/ssh", async (HttpContext ctx) =>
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
        var svc = scope.ServiceProvider.GetRequiredService<DeviceService>();
        var t = await svc.GetConsoleTargetAsync(ipId, "ssh");
        if (t == null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        ip = t.IpAddress;
        port = t.Port;
    }

    var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    var ct = ctx.RequestAborted;

    async Task SendTextAndClose(string msg, WebSocketCloseStatus status)
    {
        try
        {
            await ws.SendAsync(Encoding.UTF8.GetBytes(msg), WebSocketMessageType.Text, true, CancellationToken.None);
            await ws.CloseAsync(status, msg, CancellationToken.None);
        }
        catch { }
    }

    var buf = new byte[16384];
    var first = await ws.ReceiveAsync(buf, ct);
    if (first.MessageType == WebSocketMessageType.Close)
    {
        try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None); } catch { }
        return;
    }

    SshCreds creds;
    try
    {
        creds = JsonSerializer.Deserialize<SshCreds>(Encoding.UTF8.GetString(buf, 0, first.Count))
            ?? throw new JsonException();
        if (string.IsNullOrWhiteSpace(creds.Username)) throw new JsonException();
    }
    catch
    {
        await SendTextAndClose("invalid credentials message", WebSocketCloseStatus.InvalidPayloadData);
        return;
    }

    var auth = new List<AuthenticationMethod>();
    if (!string.IsNullOrEmpty(creds.Password))
        auth.Add(new PasswordAuthenticationMethod(creds.Username, creds.Password));
    if (!string.IsNullOrEmpty(creds.PrivateKey))
        auth.Add(new PrivateKeyAuthenticationMethod(creds.Username,
            new PrivateKeyFile(new MemoryStream(Encoding.UTF8.GetBytes(creds.PrivateKey)))));
    if (auth.Count == 0)
    {
        await SendTextAndClose("username plus password or private key required", WebSocketCloseStatus.PolicyViolation);
        return;
    }

    using var client = new SshClient(new Renci.SshNet.ConnectionInfo(ip, port, creds.Username, auth.ToArray()));
    try
    {
        client.Connect();
    }
    catch (Exception ex)
    {
        await SendTextAndClose("SSH connect failed: " + ex.Message, WebSocketCloseStatus.InternalServerError);
        return;
    }

    var cols = creds.Cols > 0 ? (uint)creds.Cols : 80u;
    var rows = creds.Rows > 0 ? (uint)creds.Rows : 24u;
    using var shell = client.CreateShellStream("xterm-256color", cols, rows, 800, 600, 4096);
    var toDevice = PumpWsToShell(ws, shell, ct);
    var toBrowser = PumpStreamToWs(shell, ws, ct);
    await Task.WhenAny(toDevice, toBrowser);
    try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None); } catch { }
    try { client.Disconnect(); } catch { }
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

static async Task PumpWsToStream(WebSocket ws, Stream stream, CancellationToken ct)
{
    var buf = new byte[16384];
    while (true)
    {
        var res = await ws.ReceiveAsync(buf, ct);
        if (res.MessageType == WebSocketMessageType.Close) return;
        await stream.WriteAsync(buf.AsMemory(0, res.Count), ct);
    }
}

static async Task PumpStreamToWs(Stream stream, WebSocket ws, CancellationToken ct)
{
    var buf = new byte[16384];
    while (true)
    {
        int n = await stream.ReadAsync(buf, ct);
        if (n == 0) return;
        await ws.SendAsync(buf.AsMemory(0, n), WebSocketMessageType.Binary, true, ct);
    }
}

// WebSocket -> SSH shell stream. Binary frames are terminal input; text frames are control
// messages ({"resize":{cols,rows}}) and are not forwarded to the shell.
static async Task PumpWsToShell(WebSocket ws, Renci.SshNet.ShellStream shell, CancellationToken ct)
{
    var buf = new byte[16384];
    while (true)
    {
        var res = await ws.ReceiveAsync(buf, ct);
        if (res.MessageType == WebSocketMessageType.Close) return;
        if (res.MessageType == WebSocketMessageType.Text)
        {
            var txt = Encoding.UTF8.GetString(buf, 0, res.Count);
            if (txt.StartsWith("{\"resize\"", StringComparison.Ordinal))
            {
                try
                {
                    using var doc = JsonDocument.Parse(txt);
                    var r = doc.RootElement.GetProperty("resize");
                    var c = (uint)r.GetProperty("cols").GetInt32();
                    var rw = (uint)r.GetProperty("rows").GetInt32();
                    shell.ChangeWindowSize(c, rw, c * 8, rw * 16);
                }
                catch { }
                continue;
            }
        }
        await shell.WriteAsync(buf.AsMemory(0, res.Count), ct);
    }
}

record SshCreds
{
    public string Username { get; set; } = "";
    public string? Password { get; set; }
    public string? PrivateKey { get; set; }
    public int Cols { get; set; }
    public int Rows { get; set; }
}
