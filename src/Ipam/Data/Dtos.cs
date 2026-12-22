namespace Ipam.Data;

public record IpDto(
    int Id,
    string IpAddress,
    int? SubnetId,
    string? SubnetNetwork,
    IpSource Source,
    DateTime AddedAt,
    DateTime? LastSeenAt,
    bool Online,
    string? HttpUrl,
    string? OpenPorts,
    string SiteBaseUrl = "",  // "" = local site; otherwise remote site base URL
    string? SiteName = null,  // display name of the site that owns this IP row (null = local)
    string? Mac = null,       // MAC of the device row that owns this IP (IPs are linked to the MAC, not the merged device)
    int? VncPort = null,       // detected VNC port (console button only — credentials are never stored server-side)
    int? SshPort = null,       // detected SSH port (terminal button only — credentials are never stored server-side)
    string? Hostname = null); // detected reverse-DNS hostname (hint only — never auto-assigned as device name)

public record DeviceDto(
    int Id,
    string Mac,
    string? Vendor,
    string? Name,
    bool IsHidden,
    bool IsDeleted,
    DateTime CreatedAt,
    DateTime? DeletedAt,
    DateTime? LastSeenAt,
    bool Online,
    List<IpDto> IpAddresses,
    string? SiteName = null,        // null = local device row; otherwise the site that owns the row
    List<string>? SiteNames = null, // all sites this device has entries at (pills; includes the local site name when local)
    List<string>? Macs = null);     // all MACs of this logical device (merged multi-MAC device); Mac is the first of these

public record SubnetStatDto(
    int Id,              // local subnet id, or 0 when only remote sites have this network
    string Name,
    string Network,
    int DeviceCount,
    int OnlineCount,
    int UnnamedCount,
    int UnclaimedCount,
    string Key,          // base64url(Network) — route key for the merged subnet page
    List<string> Sites); // names of all sites that have this network

/// <summary>An online IP not assigned to any device. SiteBaseUrl "" = local site; otherwise the peer site that discovered it.</summary>
public record UnclaimedIpDto(string Ip, string SiteBaseUrl = "", string? SiteName = null, string? Hostname = null);

public record DashboardModel(List<DeviceDto> UnnamedDevices, List<UnclaimedIpDto> UnclaimedIps, List<SubnetStatDto> SubnetStats, List<DeviceDto> Devices, List<DeviceDto> HiddenDevices);

public record SubnetModel(
    SubnetStatDto Subnet,
    List<DeviceDto> Unnamed,
    List<UnclaimedIpDto> Unclaimed,
    List<string> HiddenUnclaimed,
    List<DeviceDto> Online,
    List<DeviceDto> Offline,
    List<DeviceDto> Hidden,
    int? LocalSubnetId); // set when a local subnet exists for this network (enables "Scan now")
