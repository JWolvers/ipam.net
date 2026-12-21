using Microsoft.EntityFrameworkCore;

namespace Ipam.Data;

public class IpamDbContext : DbContext
{
    public IpamDbContext(DbContextOptions<IpamDbContext> options) : base(options) { }

    public DbSet<Subnet> Subnets => Set<Subnet>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<DeviceIpAddress> DeviceIpAddresses => Set<DeviceIpAddress>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AppSetting>()
            .HasIndex(a => a.Key)
            .IsUnique();

        modelBuilder.Entity<Subnet>()
            .HasIndex(s => s.Network)
            .IsUnique();

        modelBuilder.Entity<Device>()
            .HasIndex(d => d.Mac)
            .IsUnique();

        modelBuilder.Entity<DeviceIpAddress>()
            .HasIndex(i => new { i.DeviceId, i.IpAddress })
            .IsUnique();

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
