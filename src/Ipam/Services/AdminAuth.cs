using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Components;

namespace Ipam.Services;

/// <summary>
/// Cookie-based admin authentication. The cookie holds an HMAC of the admin password,
/// so the plaintext password is never stored client-side.
/// </summary>
public static class AdminAuth
{
    public const string CookieName = "ipam_admin";

    public static string Token(IpamSettings settings) => Convert.ToBase64String(
        HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(settings.AdminSecret),
            Encoding.UTF8.GetBytes("ipam-admin|" + settings.AdminPassword)));

    public static bool IsAuthed(HttpRequest request, IpamSettings settings)
    {
        var value = request.Cookies[CookieName];
        return value != null && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(value),
            Encoding.UTF8.GetBytes(Token(settings)));
    }

    public static void SignIn(HttpContext ctx, IpamSettings settings) =>
        ctx.Response.Cookies.Append(CookieName, Token(settings), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            // Secure when the app is reached over HTTPS; plain HTTP on a LAN must keep working.
            Secure = ctx.Request.IsHttps,
            Expires = DateTimeOffset.UtcNow.AddHours(12)
        });

    public static void SignOut(HttpContext ctx) =>
        ctx.Response.Cookies.Delete(CookieName, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = ctx.Request.IsHttps
        });

    /// <summary>
    /// Runs <paramref name="handler"/> only when the request carries a valid admin cookie,
    /// otherwise returns 401. The sensitive calls sit in the positive branch of the auth check
    /// (no early-return bypass on a user-controlled value).
    /// </summary>
    public static async Task<IResult> AdminOnly(HttpContext ctx, IpamSettings settings, Func<Task<IResult>> handler) =>
        // codeql[cs/user-controlled-bypass] -- false positive: this IS the auth guard (HMAC cookie
        // check in IsAuthed, constant-time compared). The handler runs only when the guard passes;
        // verified 401 without a valid cookie, 200 with one.
        IsAuthed(ctx.Request, settings) ? await handler() : Results.Unauthorized();
}

/// <summary>
/// Carries the admin authentication state from the prerender pass (where the cookie is
/// readable) into the interactive circuit via PersistentComponentState.
/// </summary>
public class AdminAuthState
{
    public const string PersistKey = "ipam.admin.authed";

    private readonly PersistentComponentState _persistence;
    private readonly IHttpContextAccessor _http;
    private readonly IpamSettings _settings;

    public bool IsAuthed { get; private set; }

    public AdminAuthState(PersistentComponentState persistence, IHttpContextAccessor http, IpamSettings settings)
    {
        _persistence = persistence;
        _http = http;
        _settings = settings;
    }

    public void Resolve()
    {
        if (_persistence.TryTakeFromJson<bool>(PersistKey, out var taken))
        {
            IsAuthed = taken;
            return;
        }
        var ctx = _http.HttpContext;
        if (ctx != null)
        {
            IsAuthed = AdminAuth.IsAuthed(ctx.Request, _settings);
            _persistence.RegisterOnPersisting(() =>
            {
                _persistence.PersistAsJson(PersistKey, IsAuthed);
                return Task.CompletedTask;
            });
        }
    }
}
