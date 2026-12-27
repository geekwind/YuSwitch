using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;

namespace YuSwitch.Data.Entities;

/// <summary>Global model pricing catalog entry (mirrors LiteLLM / sub2api fallback &amp; custom catalog).</summary>
public class ModelPriceEntity
{
    public int Id { get; set; }

    [Required, MaxLength(128)]
    public string ModelName { get; set; } = "";

    [MaxLength(16)]
    public string Currency { get; set; } = "USD";

    public decimal InputPricePer1M { get; set; }
    public decimal OutputPricePer1M { get; set; }
    public decimal CacheReadPricePer1M { get; set; }
    public decimal CacheCreationPricePer1M { get; set; }
    public decimal ReasoningPricePer1M { get; set; }
    public decimal PricePerImage { get; set; }
    public decimal PricePer1MChars { get; set; }
    public decimal PricePerAudioMinute { get; set; }

    /// <summary>Prompt + cache input token threshold above which long-context multipliers apply (0 = disabled).</summary>
    public int LongContextThreshold { get; set; }
    public decimal LongContextInputMultiplier { get; set; } = 1.0m;
    public decimal LongContextOutputMultiplier { get; set; } = 1.0m;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Traffic &amp; billing group inspired by sub2api's groups:
/// owns downstream rate multiplier, peak-hour multiplier, optional subscription windows,
/// service scope, RPM cap, and gross-margin profit control.
/// </summary>
public class GroupEntity
{
    public int Id { get; set; }

    [Required, MaxLength(100)]
    public string Name { get; set; } = "";

    [MaxLength(512)]
    public string Description { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>Default downstream price multiplier for keys in this group (e.g. 1.0, 0.8, 1.5).</summary>
    public decimal RateMultiplier { get; set; } = 1.0m;

    // --- Peak hour multiplier ---
    public bool PeakRateEnabled { get; set; }
    [MaxLength(5)]
    public string PeakStart { get; set; } = ""; // "HH:mm" inclusive
    [MaxLength(5)]
    public string PeakEnd { get; set; } = "";   // "HH:mm" exclusive (must be > PeakStart)
    public decimal PeakRateMultiplier { get; set; } = 1.0m;

    // --- Billing mode: "standard" (balance) | "subscription" (sliding quota windows) ---
    [MaxLength(20)]
    public string SubscriptionType { get; set; } = "standard";

    /// <summary>Daily / weekly / monthly subscription quota caps in atomic 1e-10 CNY units (null = unlimited).</summary>
    public long? DailyLimitCny { get; set; }
    public long? WeeklyLimitCny { get; set; }
    public long? MonthlyLimitCny { get; set; }
    public int DefaultValidityDays { get; set; } = 30;

    /// <summary>JSON array of allowed ServiceEntity IDs; empty / "[]" allows all enabled services.</summary>
    public string ServiceIdsJson { get; set; } = "[]";

    public bool IsExclusive { get; set; }
    public int RpmLimit { get; set; }

    // --- Gross margin profit control (filter upstream services whose CostMultiplier exceeds threshold) ---
    public bool ProfitControlEnabled { get; set; }
    public decimal ProfitMinMargin { get; set; }
    public decimal ProfitSafetyBuffer { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public bool IsSubscriptionType => string.Equals(SubscriptionType, "subscription", StringComparison.OrdinalIgnoreCase);

    public HashSet<int> GetAllowedServiceIds()
    {
        if (string.IsNullOrWhiteSpace(ServiceIdsJson) || ServiceIdsJson.Trim() == "[]")
            return new HashSet<int>();
        try
        {
            var ids = JsonSerializer.Deserialize<List<int>>(ServiceIdsJson);
            return ids is { Count: > 0 } ? ids.ToHashSet() : new HashSet<int>();
        }
        catch
        {
            return new HashSet<int>();
        }
    }

    public decimal PeakMultiplierAt(DateTime localNow)
    {
        if (!PeakRateEnabled || PeakRateMultiplier <= 0) return 1.0m;
        if (!TimeOnly.TryParseExact(PeakStart, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
            return 1.0m;
        if (!TimeOnly.TryParseExact(PeakEnd, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
            return 1.0m;
        if (end <= start) return 1.0m;
        var t = TimeOnly.FromDateTime(localNow);
        return t >= start && t < end ? PeakRateMultiplier : 1.0m;
    }
}

/// <summary>Per-user custom multiplier override for a specific group.</summary>
public class UserGroupRateEntity
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public int GroupId { get; set; }
    public decimal RateMultiplier { get; set; } = 1.0m;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Purchasable subscription plan backed by a subscription-type Group.</summary>
public class SubscriptionPlanEntity
{
    public int Id { get; set; }
    public int GroupId { get; set; }

    [Required, MaxLength(100)]
    public string Name { get; set; } = "";

    [MaxLength(512)]
    public string Description { get; set; } = "";

    /// <summary>Price in atomic 1e-10 CNY units.</summary>
    public long PriceCny { get; set; }
    public int ValidityDays { get; set; } = 30;
    public bool ForSale { get; set; } = true;
    public int SortOrder { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Active/historical user subscription instance with sliding daily/weekly/monthly usage.</summary>
public class UserSubscriptionEntity
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public int GroupId { get; set; }
    public int? PlanId { get; set; }

    public DateTime StartsAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; } = DateTime.UtcNow.AddDays(30);

    [MaxLength(20)]
    public string Status { get; set; } = "active"; // active | expired | suspended | revoked

    /// <summary>Usage within the current windows in atomic 1e-10 CNY units.</summary>
    public long DailyUsage { get; set; }
    public long WeeklyUsage { get; set; }
    public long MonthlyUsage { get; set; }

    public DateTime? DailyWindowStart { get; set; }
    public DateTime? WeeklyWindowStart { get; set; }
    public DateTime? MonthlyWindowStart { get; set; }

    [MaxLength(512)]
    public string Notes { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
