using Microsoft.EntityFrameworkCore;

namespace Ipam.Data;

public class IpamDbContext : DbContext
{
    public IpamDbContext(DbContextOptions<IpamDbContext> options) : base(options) { }

    public DbSet<Site> Sites => Set<Site>();
    public DbSet<Subnet> Subnets => Set<Subnet>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<DeviceIpAddress> DeviceIpAddresses => Set<DeviceIpAddress>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AppSetting>()
            .HasIndex(a => a.Key)
            .IsUnique();

        modelBuilder.Entity<Site>()
            .HasIndex(s => s.BaseUrl)
            .IsUnique();

        // A subnet network is unique per site — two sites may run the same network.
        modelBuilder.Entity<Subnet>()
            .HasIndex(s => new { s.Network, s.SiteId })
            .IsUnique();

        modelBuilder.Entity<Device>()
            .HasIndex(d => d.Mac)
            .IsUnique();

        modelBuilder.Entity<DeviceIpAddress>()
            .HasIndex(i => new { i.DeviceId, i.IpAddress, i.SiteId })
            .IsUnique();

        // Enforces "one IP on one active device" per site at the database level.
        modelBuilder.Entity<DeviceIpAddress>()
            .HasIndex(i => new { i.IpAddress, i.SiteId })
            .IsUnique()
            .HasFilter("[OwnerDeleted] = 0");

        modelBuilder.Entity<DeviceIpAddress>()
            .HasOne(i => i.Device)
            .WithMany(d => d.IpAddresses)
            .HasForeignKey(i => i.DeviceId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<DeviceIpAddress>()
            .HasOne(i => i.Subnet)
            .WithMany(s => s.IpAddresses)
            .HasForeignKey(i => i.SubnetId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}
