using System.Text.Json.Serialization;

namespace Portal;

public record Account(int Id, string AppName, string Email, decimal BalanceCny, decimal TotalSpentCny, decimal UsdToCnyRate);
public record KeyList(ApiKey[] Items);
public record ApiKey(int Id, string Name, string KeyValue, string? GroupName, string AllowedModels,
    decimal QuotaLimitCny, decimal QuotaUsedCny, int MaxConcurrency, int InFlight, bool Enabled);
public record Group(int Id, string Name, string SubscriptionType, decimal RateMultiplier);
public record Subscription(int Id, string GroupName, string EffectiveStatus, DateTime ExpiresAt,
    decimal DailyUsageCny, decimal WeeklyUsageCny, decimal MonthlyUsageCny,
    decimal? DailyLimitCny, decimal? WeeklyLimitCny, decimal? MonthlyLimitCny);
public record Plan(int Id, string Name, string? Description, string GroupName, int ValidityDays,
    decimal RateMultiplier, decimal PriceCny, decimal PriceUsd, decimal? DailyLimitCny, decimal? WeeklyLimitCny,
    decimal? MonthlyLimitCny, Guid PurchaseId, string PlanVersion);
public record Offers(Subscription[] Subscriptions, Plan[] Plans, Group[] AvailableGroups);
public record Catalog(ModelPrice[] Data);
public record ModelPrice(string Id, string Currency, int LongContextThreshold,
    decimal InputCnyPer1M, decimal OutputCnyPer1M, decimal CacheReadCnyPer1M, decimal CacheCreationCnyPer1M, decimal ReasoningCnyPer1M,
    decimal InputPricePer1M, decimal OutputPricePer1M, decimal CacheReadPricePer1M, decimal CacheCreationPricePer1M, decimal ReasoningPricePer1M,
    bool Vision, bool Tools, bool Reasoning, bool Embeddings, bool Rerank, bool ImageGen, bool Audio);
public record Usage(long Id, DateTime Timestamp, string Model, bool LongContextApplied, int PromptTokens, int CompletionTokens,
    int ReasoningTokens, int CacheReadTokens, int CacheCreationTokens, decimal RateMultiplier, string BillingType,
    string GroupName, string StatusCode, bool Success, decimal CostCny, string BillingStatus);
public record Credit(long Id, DateTime CreatedAt, string Kind, decimal AmountCny, string? Reference, string? Note);
public record Logs(int Total, Usage[] Items);
public record Ledger(int Total, Credit[] Entries);
public record ApiError(string? Error);
public record NewKey(string Name, string AllowedModels, int? GroupId);
public record KeyState(bool Enabled);
public record Purchase(int PlanId, Guid OperationId, string PlanVersion);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Account))]
[JsonSerializable(typeof(KeyList))]
[JsonSerializable(typeof(Offers))]
[JsonSerializable(typeof(Catalog))]
[JsonSerializable(typeof(Logs))]
[JsonSerializable(typeof(Ledger))]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(NewKey))]
[JsonSerializable(typeof(KeyState))]
[JsonSerializable(typeof(Purchase))]
internal partial class PortalJson : JsonSerializerContext;
