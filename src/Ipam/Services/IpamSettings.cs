namespace Ipam.Services;

public class IpamSettings
{
    public string DataPath { get; set; } = "ipam.db";
    public string AdminPassword { get; set; } = "admin";
    public string AdminSecret { get; set; } = "ipam-dev-secret-change-me";
    public int PollIntervalSeconds { get; set; } = 30;
    public int OnlineWindowSeconds { get; set; } = 120;
}
