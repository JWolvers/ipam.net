namespace Ipam.Data;

public enum IpSource
{
    Discovered = 0,
    Manual = 1
}

public class Subnet
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Network { get; set; } = ""; // CIDR, e.g. 192.168.1.0/24
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<DeviceIpAddress> IpAddresses { get; set; } = new();
}

public class Device
{
    public int Id { get; set; }
    public string Mac { get; set; } = ""; // normalized, unique — the device identity
    public string? Name { get; set; } // null/empty = unnamed (discovered but not named yet)
    public string? VncPassword { get; set; } // device-specific VNC password (falls back to the configured default)
    public bool IsHidden { get; set; }
    public bool IsDeleted { get; set; } // recycle bin
    public DateTime? DeletedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastSeenAt { get; set; }
    public List<DeviceIpAddress> IpAddresses { get; set; } = new();
}

public class AppSetting
{
    public int Id { get; set; }
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

public class DeviceIpAddress
{
    public int Id { get; set; }
    public int DeviceId { get; set; }
    public Device Device { get; set; } = null!;
    public string IpAddress { get; set; } = "";
    public int? SubnetId { get; set; }
    public Subnet? Subnet { get; set; }
    public IpSource Source { get; set; }
    // Denormalized copy of Device.IsDeleted so a partial unique index on IpAddress
    // can enforce "an IP belongs to at most one active device" in SQLite.
    public bool OwnerDeleted { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastSeenAt { get; set; }
    // VNC support: detected port + periodically refreshed framebuffer thumbnail
    public int? VncPort { get; set; }
    public byte[]? Thumbnail { get; set; }
    public DateTime? ThumbnailAt { get; set; }
    // Comma-separated list of open TCP ports found by the port scanner (e.g. "22,80,443,5900")
    public string? OpenPorts { get; set; }
}
