using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using YuSwitch.Services;

namespace YuSwitch.Data.Entities;

public class UserEntity
{
    public int Id { get; set; }
    public string Email { get; set; } = "";
    public string Username { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    // Fixed-point 1e-10 CNY units (10 decimal places matching sub2api decimal(20,10)).
    public long Balance { get; set; }
    public long TotalSpent { get; set; }
    [NotMapped] public decimal BalanceCny => BillingPrecision.ToCny(Balance);
    [NotMapped] public decimal TotalSpentCny => BillingPrecision.ToCny(TotalSpent);
    public string Status { get; set; } = "active";
    public bool Enabled { get; set; } = true;
    [MaxLength(20)]
    public string Role { get; set; } = "user"; // user | admin
    [NotMapped] public bool IsAdmin => string.Equals(Role, "admin", StringComparison.OrdinalIgnoreCase);
    public bool EmailVerified { get; set; }
    [MaxLength(128)]
    public string? MachineUid { get; set; }
    [MaxLength(32)]
    public string? Phone { get; set; }
    public bool IsGuest { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public ICollection<UserSessionEntity> Sessions { get; set; } = new List<UserSessionEntity>();
    public ICollection<ApiKeyEntity> ApiKeys { get; set; } = new List<ApiKeyEntity>();
}

public class UserSessionEntity
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public UserEntity? User { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? IpAddress { get; set; }
    public DateTime? RevokedAt { get; set; }
}

public class CreditLedgerEntry
{
    public long Id { get; set; }
    public int UserId { get; set; }
    public UserEntity? User { get; set; }
    // Optional per-action token shared by manual adjustments and portal purchases.
    public Guid? OperationId { get; set; }
    public long AmountCents { get; set; }
    public string Kind { get; set; } = "grant";
    public string Reference { get; set; } = "";
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Tracks billing idempotency per (UserId, ApiKeyId, IdempotencyKey).
/// Isolated by user and API key, bound to a request payload hash so reusing
/// the same key with different content returns 409 Conflict.
/// </summary>
public class BillingIdempotencyEntity
{
    public long Id { get; set; }
    public int UserId { get; set; }
    public int ApiKeyId { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public string? PendingOwner { get; set; }
    public string Status { get; set; } = "pending"; // pending | charged | failed
    public long Cost { get; set; }
    public string TraceRequestId { get; set; } = "";
    public int? ResponseStatusCode { get; set; }
    public string? ResponseContentType { get; set; }
    public string? ResponseBody { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
