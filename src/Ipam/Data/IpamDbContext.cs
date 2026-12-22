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

        // A subnet network is unique within this site's database. Across sites the same
        // network may exist — each site has its own DB, so uniqueness stays per-site.
        modelBuilder.Entity<Subnet>()
            .HasIndex(s => s.Network)
            .IsUnique();

        modelBuilder.Entity<Device>()
            .HasIndex(d => d.Mac)
            .IsUnique();

        modelBuilder.Entity<Device>()
            .HasIndex(d => d.GroupKey);

        modelBuilder.Entity<DeviceIpAddress>()
            .HasIndex(i => new { i.DeviceId, i.IpAddress })
            .IsUnique();

        // Enforces "one IP on one active device" at the database level. This DB is one
        // site's own data, so this is exactly the per-site uniqueness across sites.
        modelBuilder.Entity<DeviceIpAddress>()
            .HasIndex(i => i.IpAddress)
            .HasDatabaseName("IX_DeviceIpAddresses_Ip_Active")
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
