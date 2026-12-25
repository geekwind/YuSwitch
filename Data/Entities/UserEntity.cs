namespace YuSwitch.Data.Entities;

public class UserEntity
{
    public int Id { get; set; }
    public string Email { get; set; } = "";
    public string Username { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    // Integer minor currency units (cents) avoid floating-point billing drift.
    public long Balance { get; set; }
    public long TotalSpent { get; set; }
    public string Status { get; set; } = "active";
    public bool Enabled { get; set; } = true;
    public bool EmailVerified { get; set; }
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
    public long AmountCents { get; set; }
    public string Kind { get; set; } = "grant";
    public string Reference { get; set; } = "";
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
