namespace Ipam.Services;

public class IpamSettings
{
    public string DataPath { get; set; } = "ipam.db";
    public string AdminPassword { get; set; } = "admin";
    public string AdminSecret { get; set; } = "ipam-dev-secret-change-me";
    public int PollIntervalSeconds { get; set; } = 30;
    public int OnlineWindowSeconds { get; set; } = 120;
    // Multi-site: this instance's identity. SITE_URL must be reachable by peer sites
    // (e.g. http://192.168.1.10:8080 or http://[fd00::10]:8080 for IPv6).
    public string SiteName { get; set; } = "";
    public string SiteUrl { get; set; } = "";
}
