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
    int? VncPort,
    string? HttpUrl,
    string? OpenPorts,
    bool HasThumbnail);

public record VncConsoleInfo(int IpId, int DeviceId, string IpAddress, int Port, string? Password);

public record WebInfo(int IpId, int DeviceId, string Url);

public record DeviceDto(
    int Id,
    string Mac,
    string? Vendor,
    string? Name,
    string? VncPassword,
    bool IsHidden,
    bool IsDeleted,
    DateTime CreatedAt,
    DateTime? DeletedAt,
    DateTime? LastSeenAt,
    bool Online,
    List<IpDto> IpAddresses);

public record SubnetStatDto(int Id, string Name, string Network, int DeviceCount, int OnlineCount, int UnnamedCount, int UnclaimedCount);

public record DashboardModel(List<DeviceDto> UnnamedDevices, List<string> UnclaimedIps, List<string> HiddenUnclaimedIps, List<SubnetStatDto> SubnetStats, List<DeviceDto> Devices);

public record SubnetModel(SubnetStatDto Subnet, List<DeviceDto> Unnamed, List<string> Unclaimed, List<string> HiddenUnclaimed, List<DeviceDto> Online, List<DeviceDto> Offline, List<DeviceDto> Hidden);
