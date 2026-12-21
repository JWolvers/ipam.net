namespace Ipam.Services;

public class IpamSettings
{
    public string DataPath { get; set; } = "ipam.db";
    public string AdminPassword { get; set; } = "admin";
    public string AdminSecret { get; set; } = "ipam-dev-secret-change-me";
    public int PollIntervalSeconds { get; set; } = 30;
    public int OnlineWindowSeconds { get; set; } = 120;
    // Multi-site: this instance's identity. SiteUrl must be reachable by peer sites
    // (e.g. http://192.168.1.10:8080 or http://[fd00::10]:8080 for IPv6).
    public string SiteName { get; set; } = "";
    public string SiteUrl { get; set; } = "";

    // All of the above (except DataPath, which locates the DB itself) are stored in the
    // DB (AppSettings) and edited on the Configuration page. Env vars only seed initial
    // values. These are the AppSettings keys:
    public const string KAdminPassword = "admin_password";
    public const string KAdminSecret = "admin_secret";
    public const string KPollInterval = "poll_interval_seconds";
    public const string KOnlineWindow = "online_window_seconds";
    public const string KSiteName = "site_name";
    public const string KSiteUrl = "site_url";

    public void Apply(string key, string? value)
    {
        switch (key)
        {
            case KAdminPassword: if (!string.IsNullOrEmpty(value)) AdminPassword = value; break;
            case KAdminSecret: if (!string.IsNullOrEmpty(value)) AdminSecret = value; break;
            case KPollInterval:
                if (int.TryParse(value, out var p) && p >= 5) PollIntervalSeconds = p;
                break;
            case KOnlineWindow:
                if (int.TryParse(value, out var w) && w > 0) OnlineWindowSeconds = w;
                break;
            case KSiteName: SiteName = value ?? ""; break;
            case KSiteUrl: SiteUrl = value ?? ""; break;
        }
    }
}
