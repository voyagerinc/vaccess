using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Voyager.ControlApi.Data;

public sealed class VoyagerDbContext(DbContextOptions<VoyagerDbContext> options) : DbContext(options)
{
    public DbSet<OrganizationEntity> Organizations => Set<OrganizationEntity>();
    public DbSet<UserEntity> Users => Set<UserEntity>();
    public DbSet<MembershipEntity> Memberships => Set<MembershipEntity>();
    public DbSet<RefreshSessionEntity> RefreshSessions => Set<RefreshSessionEntity>();
    public DbSet<DeviceEntity> Devices => Set<DeviceEntity>();
    public DbSet<DeviceIdentityEntity> DeviceIdentities => Set<DeviceIdentityEntity>();
    public DbSet<EnrollmentTokenEntity> EnrollmentTokens => Set<EnrollmentTokenEntity>();
    public DbSet<AccessPolicyEntity> AccessPolicies => Set<AccessPolicyEntity>();
    public DbSet<LicenseEntity> Licenses => Set<LicenseEntity>();
    public DbSet<ConnectionEventEntity> ConnectionEvents => Set<ConnectionEventEntity>();
    public DbSet<AuditEventEntity> AuditEvents => Set<AuditEventEntity>();
    public DbSet<RelayNodeEntity> RelayNodes => Set<RelayNodeEntity>();
    public DbSet<IssuedLicenseEntity> IssuedLicenses => Set<IssuedLicenseEntity>();
    public DbSet<TunnelSessionEntity> TunnelSessions => Set<TunnelSessionEntity>();
    public DbSet<AgentReleaseEntity> AgentReleases => Set<AgentReleaseEntity>();
    public DbSet<RemoteAppActivationEntity> RemoteAppActivations => Set<RemoteAppActivationEntity>();
    public DbSet<RemoteAppLicenseEntity> RemoteAppLicenses => Set<RemoteAppLicenseEntity>();
    public DbSet<PlatformSecretEntity> PlatformSecrets => Set<PlatformSecretEntity>();
    public DbSet<SupportTicketEntity> SupportTickets => Set<SupportTicketEntity>();
    public DbSet<SupportMessageEntity> SupportMessages => Set<SupportMessageEntity>();
    public DbSet<VpnSessionEntity> VpnSessions => Set<VpnSessionEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UserEntity>(b =>
        {
            b.HasIndex(u => u.NormalizedEmail).IsUnique();
        });

        modelBuilder.Entity<MembershipEntity>(b =>
        {
            b.HasIndex(m => new { m.OrganizationId, m.UserId }).IsUnique();
        });

        modelBuilder.Entity<DeviceEntity>(b =>
        {
            b.HasIndex(d => new { d.OrganizationId, d.HardwareFingerprint }).IsUnique();
            b.HasIndex(d => d.PrivateOverlayIp);
        });

        modelBuilder.Entity<DeviceIdentityEntity>(b =>
        {
            b.HasIndex(i => i.DeviceId).IsUnique();
        });

        modelBuilder.Entity<EnrollmentTokenEntity>(b =>
        {
            b.HasIndex(t => t.TokenHash).IsUnique();
        });

        modelBuilder.Entity<LicenseEntity>(b =>
        {
            b.HasIndex(l => l.OrganizationId).IsUnique();
        });

        modelBuilder.Entity<RelayNodeEntity>(b =>
        {
            b.HasIndex(r => r.Name).IsUnique();
        });

        modelBuilder.Entity<IssuedLicenseEntity>(b =>
        {
            b.HasIndex(l => l.KeyHash).IsUnique();
        });

        modelBuilder.Entity<RemoteAppActivationEntity>(b =>
        {
            b.HasIndex(a => new { a.OrganizationId, a.MachineIdHash });
        });

        modelBuilder.Entity<RemoteAppLicenseEntity>(b =>
        {
            b.HasIndex(l => l.OrganizationId).IsUnique();
        });

        modelBuilder.Entity<PlatformSecretEntity>(b =>
        {
            b.HasKey(p => p.Name);
        });

        modelBuilder.Entity<SupportTicketEntity>(b =>
        {
            b.HasIndex(t => t.OrganizationId);
        });

        modelBuilder.Entity<SupportMessageEntity>(b =>
        {
            b.HasIndex(m => m.TicketId);
        });

        modelBuilder.Entity<VpnSessionEntity>(b =>
        {
            b.HasIndex(v => v.OrganizationId);
            b.HasIndex(v => v.GatewayDeviceId);
        });

        modelBuilder.Entity<TunnelSessionEntity>(b =>
        {
            b.HasIndex(t => new { t.TargetDeviceId, t.DeliveredToHost });
        });

        if (Database.IsSqlite())
        {
            var converter = new DateTimeOffsetToBinaryConverter();
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var prop in entityType.ClrType.GetProperties())
                {
                    if (prop.PropertyType == typeof(DateTimeOffset) || prop.PropertyType == typeof(DateTimeOffset?))
                    {
                        modelBuilder.Entity(entityType.Name).Property(prop.Name).HasConversion(converter);
                    }
                }
            }
        }
    }
}
