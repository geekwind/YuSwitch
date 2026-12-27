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
    public DbSet<BillingIdempotencyEntity> IdempotencyRecords => Set<BillingIdempotencyEntity>();
    public DbSet<ModelPriceEntity> ModelCatalog => Set<ModelPriceEntity>();
    public DbSet<GroupEntity> Groups => Set<GroupEntity>();
    public DbSet<UserGroupRateEntity> UserGroupRates => Set<UserGroupRateEntity>();
    public DbSet<SubscriptionPlanEntity> SubscriptionPlans => Set<SubscriptionPlanEntity>();
    public DbSet<UserSubscriptionEntity> UserSubscriptions => Set<UserSubscriptionEntity>();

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
            e.HasIndex(x => x.GroupId);
            e.HasOne(x => x.OwnerUser).WithMany(x => x.ApiKeys).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Group).WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<ModelPriceEntity>(e =>
        {
            e.HasIndex(x => x.ModelName).IsUnique();
        });

        b.Entity<GroupEntity>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            e.HasIndex(x => x.Enabled);
        });

        b.Entity<UserGroupRateEntity>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.GroupId }).IsUnique();
        });

        b.Entity<SubscriptionPlanEntity>(e =>
        {
            e.HasIndex(x => x.GroupId);
            e.HasIndex(x => x.ForSale);
        });

        b.Entity<UserSubscriptionEntity>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.GroupId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.Status, x.ExpiresAt });
        });

        b.Entity<UserEntity>(e =>
        {
            e.HasIndex(x => x.Email).IsUnique();
            e.HasIndex(x => x.Username).IsUnique();
            e.HasIndex(x => x.MachineUid).IsUnique().HasFilter("\"MachineUid\" IS NOT NULL");
            e.HasIndex(x => x.Phone).IsUnique().HasFilter("\"Phone\" IS NOT NULL");
        });
        b.Entity<UserSessionEntity>(e => { e.HasIndex(x => x.TokenHash).IsUnique(); e.HasIndex(x => new { x.UserId, x.ExpiresAt }); });
        b.Entity<CreditLedgerEntry>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
            e.HasIndex(x => new { x.UserId, x.OperationId }).IsUnique().HasFilter("OperationId IS NOT NULL");
        });
        b.Entity<BillingIdempotencyEntity>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.ApiKeyId, x.IdempotencyKey }).IsUnique();
            e.Property(x => x.IdempotencyKey).HasMaxLength(256);
            e.Property(x => x.RequestHash).HasMaxLength(64);
            e.Property(x => x.Status).HasMaxLength(32);
            e.Property(x => x.TraceRequestId).HasMaxLength(128);
            e.Property(x => x.ResponseContentType).HasMaxLength(128);
        });

        b.Entity<UsageLogEntity>(e =>
        {
            e.HasIndex(x => x.Timestamp);
            e.HasIndex(x => x.Model);
            e.HasIndex(x => x.ApiKeyName);
            e.HasIndex(x => x.RequestId);
            e.HasIndex(x => new { x.ApiKeyId, x.IdempotencyKey });
        });

        b.Entity<SettingEntity>(e =>
        {
            e.HasIndex(x => x.Key).IsUnique();
        });
    }
}
