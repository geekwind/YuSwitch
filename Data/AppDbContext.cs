using Microsoft.EntityFrameworkCore;
using YuSwitch.Data.Entities;

namespace YuSwitch.Data;

/// <summary>
/// EF Core DbContext for the gateway. Default provider is SQLite (zero-config);
/// switch to PostgreSQL/MySQL by changing the connection string + provider package.
/// </summary>
public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<ServiceEntity> Services => Set<ServiceEntity>();
    public DbSet<ModelEntity> Models => Set<ModelEntity>();
    public DbSet<ApiKeyEntity> ApiKeys => Set<ApiKeyEntity>();
    public DbSet<UsageLogEntity> UsageLogs => Set<UsageLogEntity>();
    public DbSet<SettingEntity> Settings => Set<SettingEntity>();
    public DbSet<UserEntity> Users => Set<UserEntity>();
    public DbSet<UserSessionEntity> UserSessions => Set<UserSessionEntity>();
    public DbSet<CreditLedgerEntry> CreditLedger => Set<CreditLedgerEntry>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<ServiceEntity>(e =>
        {
            e.HasIndex(x => x.ProviderType);
            e.HasIndex(x => x.Enabled);
            e.Property(x => x.CredentialsJson).HasMaxLength(4096);
            e.HasMany(x => x.Models)
             .WithOne(x => x.Service)
             .HasForeignKey(x => x.ServiceId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ModelEntity>(e =>
        {
            e.HasIndex(x => x.ModelName);
            e.HasIndex(x => new { x.ServiceId, x.ModelName });
        });

        b.Entity<ApiKeyEntity>(e =>
        {
            e.HasIndex(x => x.KeyValue).IsUnique();
            e.HasIndex(x => x.Enabled);
            e.HasIndex(x => x.UserId);
            e.HasOne(x => x.OwnerUser).WithMany(x => x.ApiKeys).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<UserEntity>(e => { e.HasIndex(x => x.Email).IsUnique(); e.HasIndex(x => x.Username).IsUnique(); });
        b.Entity<UserSessionEntity>(e => { e.HasIndex(x => x.TokenHash).IsUnique(); e.HasIndex(x => new { x.UserId, x.ExpiresAt }); });
        b.Entity<CreditLedgerEntry>(e => { e.HasIndex(x => new { x.UserId, x.CreatedAt }); });

        b.Entity<UsageLogEntity>(e =>
        {
            e.HasIndex(x => x.Timestamp);
            e.HasIndex(x => x.Model);
            e.HasIndex(x => x.ApiKeyName);
            e.HasIndex(x => x.RequestId).IsUnique().HasFilter("RequestId <> ''");
        });

        b.Entity<SettingEntity>(e =>
        {
            e.HasIndex(x => x.Key).IsUnique();
        });
    }
}
