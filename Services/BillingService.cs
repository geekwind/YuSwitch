using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using YuSwitch.Data;
using YuSwitch.Data.Entities;
using YuSwitch.Models;

namespace YuSwitch.Services;

public sealed class BillingService
{
    private readonly IDbContextFactory<AppDbContext> _dbf;
    private readonly BillingWriter _writer;
    private readonly UsageService? _usage;
    private readonly ConfigService? _config;
    private readonly AppSettingsService? _settings;
    public BillingService(
        IDbContextFactory<AppDbContext> dbf,
        UsageService? usage = null,
        ConfigService? config = null,
        AppSettingsService? settings = null)
    {
        _dbf = dbf;
        _writer = new BillingWriter(dbf);
        _usage = usage;
        _config = config;
        _settings = settings;
    }

    public readonly record struct CostBreakdown(
        long BaseCost,
        long ActualCost,
        long UpstreamCost,
        long InputCost,
        long OutputCost,
        long CacheCreationCost,
        long CacheReadCost,
        long ReasoningCost,
        decimal RateMultiplier,
        decimal ServiceCostMultiplier,
        decimal UsdToCnyRate,
        bool LongContextApplied);

    public readonly record struct IdempotencyContext(
        string TraceRequestId,
        string BillingId,
        bool IsClientIdempotencyKey,
        string RequestHash);

    public sealed record IdempotencyDecision(
        string Kind, // proceed | conflict | replay
        string? ErrorMessage = null,
        int? ReplayStatusCode = null,
        string? ReplayContentType = null,
        string? ReplayBody = null)
    {
        public static IdempotencyDecision Proceed() => new("proceed");
        public static IdempotencyDecision Conflict(string message) => new("conflict", ErrorMessage: message);
        public static IdempotencyDecision Replay(int statusCode, string contentType, string body) =>
            new("replay", ReplayStatusCode: statusCode, ReplayContentType: contentType, ReplayBody: body);
    }

    /// <summary>X-Request-Id is strictly for tracing; falls back to a fresh GUID.</summary>
    public static string ResolveTraceRequestId(HttpRequest request)
    {
        var raw = request.Headers["X-Request-Id"].FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(raw) ? Guid.NewGuid().ToString("N") : raw;
    }

    /// <summary>Standard Idempotency-Key controls billing deduplication.
    /// When omitted/blank, generate a fresh server-unique billing ID each time.</summary>
    public static (string Key, bool IsClientProvided) ResolveIdempotencyKey(HttpRequest request)
    {
        var raw = request.Headers["Idempotency-Key"].FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(raw)
            ? ("srv-" + Guid.NewGuid().ToString("N"), false)
            : (raw, true);
    }

    public static string ComputeRequestHash(string endpointTag, ReadOnlySpan<byte> bodyBytes)
    {
        var prefix = Encoding.UTF8.GetBytes(endpointTag + "\n");
        var combined = new byte[prefix.Length + bodyBytes.Length];
        prefix.CopyTo(combined, 0);
        bodyBytes.CopyTo(combined.AsSpan(prefix.Length));
        return Convert.ToHexString(SHA256.HashData(combined)).ToLowerInvariant();
    }

    public static IdempotencyContext CreateContext(HttpRequest request, string endpointTag, ReadOnlySpan<byte> bodyBytes)
    {
        var traceId = ResolveTraceRequestId(request);
        var (billingId, isClientKey) = ResolveIdempotencyKey(request);
        var hash = isClientKey ? ComputeRequestHash(endpointTag, bodyBytes) : "";
        return new IdempotencyContext(traceId, billingId, isClientKey, hash);
    }

    /// <summary>Fallback usage estimator used only when an upstream succeeds (200)
    /// without returning token counts, ensuring normal responses are always billed.</summary>
    public static Usage EstimateChatUsage(ChatRequest req, string? outputText, string? reasoningText = null)
    {
        long promptUnits = 0;
        foreach (var m in req.Messages)
        {
            promptUnits += CountTokenUnits(m.Content) + 16;
            if (m.Parts is { Count: > 0 })
                foreach (var p in m.Parts)
                    promptUnits += p.Type == "text" ? CountTokenUnits(p.Text) : 340; // rough vision token floor
        }
        long completionUnits = CountTokenUnits(outputText) + CountTokenUnits(reasoningText);
        var prompt = (int)Math.Max(1, promptUnits / 4);
        var completion = completionUnits > 0 ? (int)Math.Max(1, completionUnits / 4) : 0;
        return new Usage
        {
            PromptTokens = prompt,
            CompletionTokens = completion,
            TotalTokens = prompt + completion,
        };
    }

    // Some vendors return a placeholder usage object full of zeros. Treat it
    // like missing usage rather than letting a successful request escape billing.
    public static Usage? ReportedUsage(Usage? usage) =>
        usage is not null && (usage.PromptTokens > 0 || usage.CompletionTokens > 0 ||
            usage.CacheReadInputTokens > 0 || usage.CacheCreationInputTokens > 0 ||
            usage.ReasoningTokens > 0) ? usage : null;

    public static Usage EstimateEmbeddingUsage(EmbeddingRequest req)
    {
        long units = 0;
        foreach (var s in req.Input) units += CountTokenUnits(s);
        var prompt = (int)Math.Max(1, units / 4);
        return new Usage { PromptTokens = prompt, TotalTokens = prompt };
    }

    private static long CountTokenUnits(string? s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        long units = 0;
        foreach (var ch in s) units += ch >= 0x2E80 ? 4 : 1;
        return units;
    }

    public async Task<(bool Allowed, string? Error)> PreflightAsync(ApiKeyEntity? key, CancellationToken ct)
    {
        if (key is null) return (true, null);
        await using var db = await _dbf.CreateDbContextAsync(ct);

        var dbKey = await db.ApiKeys.AsNoTracking().SingleOrDefaultAsync(x => x.Id == key.Id, ct) ?? key;
        var utcNow = DateTime.UtcNow;

        if (dbKey.QuotaLimit > 0 && dbKey.QuotaUsed >= dbKey.QuotaLimit)
            return (false, "api key quota exceeded");
        if (dbKey.RateLimit5h > 0 && !WindowExpired(dbKey.Window5hStart, TimeSpan.FromHours(5), utcNow) && dbKey.Usage5h >= dbKey.RateLimit5h)
            return (false, "api key 5h spend limit exceeded");
        if (dbKey.RateLimit1d > 0 && !WindowExpired(dbKey.Window1dStart, TimeSpan.FromHours(24), utcNow) && dbKey.Usage1d >= dbKey.RateLimit1d)
            return (false, "api key daily spend limit exceeded");
        if (dbKey.RateLimit7d > 0 && !WindowExpired(dbKey.Window7dStart, TimeSpan.FromDays(7), utcNow) && dbKey.Usage7d >= dbKey.RateLimit7d)
            return (false, "api key 7d spend limit exceeded");

        if (dbKey.UserId is not int uid) return (true, null);

        var u = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == uid, ct);
        if (u is null || !u.Enabled || u.Status != "active") return (false, "account disabled");

        GroupEntity? group = null;
        if (dbKey.GroupId is int gid)
        {
            group = _config?.FindGroup(gid)
                ?? await db.Groups.AsNoTracking().SingleOrDefaultAsync(g => g.Id == gid && g.Enabled, ct);
            if (group is null) return (false, "group disabled or not found");
        }

        if (group is { IsSubscriptionType: true })
        {
            var subCheck = SubscriptionService.CheckPreflight(db, uid, group, utcNow);
            return (subCheck.Allowed, subCheck.Error);
        }

        if (u.Balance <= 0) return (false, "insufficient balance");
        return (true, null);
    }

    public readonly record struct ConnectivityBillingStatus(
        bool BillingOk,
        string? BillingError,
        decimal? BalanceCny,
        decimal? BalanceUsd,
        string Currency);

    /// <summary>Inspect billing/balance readiness for connectivity diagnostics without rejecting HTTP 402.</summary>
    public async Task<ConnectivityBillingStatus> InspectConnectivityAsync(ApiKeyEntity? key, CancellationToken ct)
    {
        var (allowed, err) = await PreflightAsync(key, ct);
        if (key?.UserId is not int uid)
        {
            return new ConnectivityBillingStatus(allowed, err, null, null, "CNY");
        }
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var u = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == uid, ct);
        if (u is null)
        {
            return new ConnectivityBillingStatus(false, err ?? "account not found", null, null, "CNY");
        }
        var fx = _settings?.UsdToCnyRate ?? 7.2m;
        return new ConnectivityBillingStatus(
            allowed,
            err,
            BillingPrecision.ToCny(u.Balance),
            BillingPrecision.ToUsd(u.Balance, fx),
            "CNY");
    }

    private static bool WindowExpired(DateTime? start, TimeSpan window, DateTime utcNow) =>
        start is null || (utcNow - start.Value) >= window;

    // An already paid response can be retrieved even if that transaction
    // consumed the final cent. Never create a new reservation on a denial.
    public async Task<IdempotencyDecision> PrepareRequestAsync(
        ApiKeyEntity? key, IdempotencyContext idem, CancellationToken ct)
    {
        var preflight = await PreflightAsync(key, ct);
        if (preflight.Allowed)
            return await BeginRequestAsync(key, idem.BillingId, idem.IsClientIdempotencyKey,
                idem.RequestHash, idem.TraceRequestId, ct);

        if (key?.UserId is int uid && idem.IsClientIdempotencyKey)
        {
            await using var db = await _dbf.CreateDbContextAsync(ct);
            var paid = await db.IdempotencyRecords.AsNoTracking().SingleOrDefaultAsync(
                x => x.UserId == uid && x.ApiKeyId == key.Id && x.IdempotencyKey == idem.BillingId &&
                     x.Status == "charged" && db.Users.Any(u => u.Id == uid && u.Enabled && u.Status == "active") &&
                     db.ApiKeys.Any(k => k.Id == key.Id && k.Enabled && k.UserId == uid), ct);
            if (paid is not null) return CompletedDecision(paid, idem.RequestHash);
        }
        return new IdempotencyDecision("denied", preflight.Error);
    }

    private static IdempotencyDecision CompletedDecision(BillingIdempotencyEntity existing, string requestHash)
    {
        if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
            return IdempotencyDecision.Conflict("idempotency key already used with different request content");
        if (existing.ResponseStatusCode is int code && existing.ResponseBody is not null)
            return IdempotencyDecision.Replay(code, existing.ResponseContentType ?? "application/json", existing.ResponseBody);
        return IdempotencyDecision.Conflict("idempotency key already used for a completed request");
    }

    public static string? RejectionMessage(string status) => status switch
    {
        "insufficient_balance" => "insufficient balance",
        "quota_exceeded" => "api key spend limit exceeded",
        "subscription_inactive" => "subscription is inactive",
        "subscription_quota_exceeded" => "subscription quota exceeded",
        "key_changed" => "api key disabled or reassigned",
        _ => null,
    };

    // Never expire a live stream by age. Only reclaim a reservation if its
    // process on this host has exited. A charged record is never reclaimed.
    private static readonly string Owner = $"{Environment.MachineName}|{Environment.ProcessId}|{Guid.NewGuid():N}";

    private static bool OwnerExited(string? owner)
    {
        if (owner is null || owner == Owner) return false;
        var parts = owner.Split('|');
        if (parts.Length != 3 || parts[0] != Environment.MachineName ||
            !int.TryParse(parts[1], out var pid) || pid <= 0 || !Guid.TryParseExact(parts[2], "N", out _))
            return false;
        if (pid == Environment.ProcessId) return true; // PID reused by this process.
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException) { return true; }
        catch (Exception) { return false; } // Unknown process state: preserve the reservation.
    }

    /// <summary>Pre-flight idempotency reservation scoped to (UserId, ApiKeyId, IdempotencyKey).
    /// Rejects mismatched payloads or concurrent in-flight duplicates with Conflict (409),
    /// and replays completed non-streaming responses when cached.</summary>
    public async Task<IdempotencyDecision> BeginRequestAsync(
        ApiKeyEntity? key, string idempotencyKey, bool isClientProvided, string requestHash, string traceRequestId, CancellationToken ct)
    {
        if (key?.UserId is not int uid || !isClientProvided || string.IsNullOrEmpty(idempotencyKey))
            return IdempotencyDecision.Proceed();

        return await _writer.ExecuteAsync(async db =>
        {
            var existing = await db.IdempotencyRecords.SingleOrDefaultAsync(
                x => x.UserId == uid && x.ApiKeyId == key.Id && x.IdempotencyKey == idempotencyKey, ct);
            if (existing is null)
            {
                db.IdempotencyRecords.Add(new BillingIdempotencyEntity
                {
                    UserId = uid,
                    ApiKeyId = key.Id,
                    IdempotencyKey = idempotencyKey,
                    RequestHash = requestHash,
                    Status = "pending",
                    PendingOwner = Owner,
                    TraceRequestId = traceRequestId,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync(ct);
                return (Commit: true, Result: IdempotencyDecision.Proceed());
            }

            if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
                return (Commit: false, Result: IdempotencyDecision.Conflict("idempotency key already used with different request content"));

            if (existing.Status == "pending" && !OwnerExited(existing.PendingOwner))
                return (Commit: false, Result: IdempotencyDecision.Conflict("a request with this idempotency key is already in progress"));

            if (existing.Status == "charged")
                return (Commit: false, Result: CompletedDecision(existing, requestHash));

            // Previous attempt failed before billing → allow clean retry.
            existing.Status = "pending";
            existing.PendingOwner = Owner;
            existing.TraceRequestId = traceRequestId;
            existing.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return (Commit: true, Result: IdempotencyDecision.Proceed());
        }, ct);
    }

    public async Task MarkFailedAsync(ApiKeyEntity? key, string idempotencyKey, bool isClientProvided, CancellationToken ct = default)
    {
        if (key?.UserId is not int uid || !isClientProvided || string.IsNullOrEmpty(idempotencyKey))
            return;
        try
        {
            await _writer.ExecuteAsync(async db =>
            {
                var existing = await db.IdempotencyRecords.SingleOrDefaultAsync(
                    x => x.UserId == uid && x.ApiKeyId == key.Id && x.IdempotencyKey == idempotencyKey, ct);
                if (existing is not null && existing.Status == "pending")
                {
                    existing.Status = "failed";
                    existing.PendingOwner = null;
                    existing.UpdatedAt = DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                    return (Commit: true, Result: true);
                }
                return (Commit: false, Result: false);
            }, ct);
        }
        catch { /* best effort */ }
    }

    /// <summary>Convenience overload for direct unit-test calls without explicit request hash / trace ID.</summary>
    public Task<(bool Charged, long Cost, string Status)> ChargeAsync(
        ApiKeyEntity? key, string modelName, Usage? usage, ConfigService config, string idempotencyKey, bool success, CancellationToken ct) =>
        ChargeAsync(key, modelName, usage, config, idempotencyKey, requestHash: "", traceRequestId: "", success, null, null, null, null, ct);

    /// <summary>Computes integer 1e-10 CNY cost from token counts and model per-1M pricing.</summary>
    public static long CalculateCost(ModelEntity model, Usage usage, decimal usdToCnyRate = BillingPrecision.DefaultUsdToCnyRate)
    {
        var price = new PricingCatalogService.ResolvedModelPrice(
            Source: "service",
            Currency: string.IsNullOrWhiteSpace(model.Currency) ? "USD" : model.Currency.Trim().ToUpperInvariant(),
            InputPricePer1M: model.InputPricePer1M,
            OutputPricePer1M: model.OutputPricePer1M,
            CacheReadPricePer1M: model.CacheReadPricePer1M,
            CacheCreationPricePer1M: model.CacheCreationPricePer1M,
            ReasoningPricePer1M: model.ReasoningPricePer1M,
            LongContextThreshold: model.LongContextThreshold,
            LongContextInputMultiplier: model.LongContextInputMultiplier > 0 ? model.LongContextInputMultiplier : 1.0m,
            LongContextOutputMultiplier: model.LongContextOutputMultiplier > 0 ? model.LongContextOutputMultiplier : 1.0m,
            PricePerImage: model.PricePerImage,
            PricePer1MChars: model.PricePer1MChars,
            PricePerAudioMinute: model.PricePerAudioMinute);
        return CalculateCostBreakdown(price, usage, usdToCnyRate, 1.0m, 1.0m).ActualCost;
    }

    public static CostBreakdown CalculateCostBreakdown(
        PricingCatalogService.ResolvedModelPrice price,
        Usage usage,
        decimal usdToCnyRate,
        decimal rateMultiplier,
        decimal serviceCostMultiplier,
        PricingCatalogService.ResolvedModelPrice? upstreamPrice = null)
    {
        var rate = usdToCnyRate > 0 ? usdToCnyRate : BillingPrecision.DefaultUsdToCnyRate;

        static (long Base, long Input, long Output, long CacheCreate, long CacheRead, long Reasoning, bool LcApplied) ComputeTokenCosts(
            PricingCatalogService.ResolvedModelPrice p, Usage u, decimal fxRate)
        {
            var fx = string.Equals(p.Currency, "USD", StringComparison.OrdinalIgnoreCase) ? fxRate : 1.0m;
            var uncachedPrompt = u.PromptTokensIncludeCached
                ? Math.Max(0, u.PromptTokens - u.CacheReadInputTokens)
                : u.PromptTokens;

            var totalContext = (long)uncachedPrompt + u.CacheReadInputTokens + u.CacheCreationInputTokens;
            var lcApplied = p.LongContextThreshold > 0 &&
                            totalContext > p.LongContextThreshold &&
                            (p.LongContextInputMultiplier > 1.0m || p.LongContextOutputMultiplier > 1.0m);

            var lcIn = lcApplied && p.LongContextInputMultiplier > 0 ? p.LongContextInputMultiplier : 1.0m;
            var lcOut = lcApplied && p.LongContextOutputMultiplier > 0 ? p.LongContextOutputMultiplier : 1.0m;

            static long ToAtomicTokenCost(long tokens, decimal per1MPrice, decimal fxMult, decimal lcMult)
            {
                if (tokens <= 0 || per1MPrice <= 0) return 0;
                var atomic = tokens * per1MPrice * fxMult * lcMult * (BillingPrecision.Scale / 1_000_000m);
                return (long)Math.Max(0m, decimal.Round(atomic, 0, MidpointRounding.AwayFromZero));
            }

            var inC = ToAtomicTokenCost(uncachedPrompt, p.InputPricePer1M, fx, lcIn);
            var crC = ToAtomicTokenCost(u.CacheReadInputTokens, p.CacheReadPricePer1M, fx, lcIn);
            var ccC = ToAtomicTokenCost(u.CacheCreationInputTokens, p.CacheCreationPricePer1M, fx, lcIn);

            long outC;
            long rsnC;
            if (p.ReasoningPricePer1M > 0)
            {
                var nonReasoning = u.CompletionTokensIncludeReasoning
                    ? Math.Max(0, u.CompletionTokens - u.ReasoningTokens)
                    : u.CompletionTokens;
                outC = ToAtomicTokenCost(nonReasoning, p.OutputPricePer1M, fx, lcOut);
                rsnC = ToAtomicTokenCost(u.ReasoningTokens, p.ReasoningPricePer1M, fx, lcOut);
            }
            else
            {
                outC = ToAtomicTokenCost(u.CompletionTokens, p.OutputPricePer1M, fx, lcOut);
                rsnC = 0;
            }

            var totalBase = inC + outC + ccC + crC + rsnC;
            if (p.PricePerImage > 0 && u.ImageCount > 0 && outC == 0)
            {
                var imgAtomic = (long)Math.Max(0m, decimal.Round(
                    u.ImageCount * p.PricePerImage * fx * BillingPrecision.Scale, 0, MidpointRounding.AwayFromZero));
                outC += imgAtomic;
                totalBase += imgAtomic;
            }
            if (p.PricePer1MChars > 0 && u.CharCount > 0 && inC == 0 && outC == 0)
            {
                var charAtomic = ToAtomicTokenCost(u.CharCount, p.PricePer1MChars, fx, 1.0m);
                inC += charAtomic;
                totalBase += charAtomic;
            }
            if (p.PricePerAudioMinute > 0 && u.AudioSeconds > 0 && inC == 0 && outC == 0)
            {
                var audAtomic = (long)Math.Max(0m, decimal.Round(
                    (u.AudioSeconds / 60m) * p.PricePerAudioMinute * fx * BillingPrecision.Scale, 0, MidpointRounding.AwayFromZero));
                inC += audAtomic;
                totalBase += audAtomic;
            }
            return (totalBase, inC, outC, ccC, crC, rsnC, lcApplied);
        }

        var (baseCost, inputCost, outputCost, cacheCreationCost, cacheReadCost, reasoningCost, lcApplied) =
            ComputeTokenCosts(price, usage, rate);

        var effRate = rateMultiplier < 0 ? 0m : rateMultiplier;
        var svcMult = serviceCostMultiplier < 0 ? 0m : serviceCostMultiplier;

        var actualCost = (long)Math.Max(0m, decimal.Round(baseCost * effRate, 0, MidpointRounding.AwayFromZero));
        var upstreamBase = upstreamPrice is not null
            ? ComputeTokenCosts(upstreamPrice, usage, rate).Base
            : baseCost;
        var upstreamCost = (long)Math.Max(0m, decimal.Round(upstreamBase * svcMult, 0, MidpointRounding.AwayFromZero));

        return new CostBreakdown(
            BaseCost: baseCost,
            ActualCost: actualCost,
            UpstreamCost: upstreamCost,
            InputCost: inputCost,
            OutputCost: outputCost,
            CacheCreationCost: cacheCreationCost,
            CacheReadCost: cacheReadCost,
            ReasoningCost: reasoningCost,
            RateMultiplier: effRate,
            ServiceCostMultiplier: svcMult,
            UsdToCnyRate: rate,
            LongContextApplied: lcApplied);
    }

    public async Task<(bool Charged, long Cost, string Status)> ChargeAsync(
        ApiKeyEntity? key, string modelName, Usage? usage, ConfigService config,
        string idempotencyKey, string requestHash, string traceRequestId, bool success,
        string? responseBody = null, string? responseContentType = null, int? responseStatusCode = null,
        UsageLogEntity? telemetry = null, CancellationToken ct = default)
    {
        if (key?.UserId is not int uid) return (true, 0, "admin");
        var effectiveTotal = usage is null
            ? 0
            : (usage.TotalTokens > 0
                ? usage.TotalTokens
                : usage.PromptTokens + usage.CompletionTokens + usage.CacheCreationInputTokens + usage.CacheReadInputTokens);
        var hasMediaUnits = usage is not null && (usage.ImageCount > 0 || usage.CharCount > 0 || usage.AudioSeconds > 0);
        if (!success || usage is null || (effectiveTotal <= 0 && !hasMediaUnits))
        {
            await MarkFailedAsync(key, idempotencyKey, !string.IsNullOrEmpty(idempotencyKey), ct);
            if (telemetry is not null)
            {
                telemetry.BillingStatus = "unbilled_no_usage";
                if (_usage is not null) await _usage.RecordAsync(telemetry);
            }
            return (false, 0, "unbilled_no_usage");
        }

        ServiceEntity? svc = !string.IsNullOrEmpty(telemetry?.ServiceName)
            ? config.Snapshot.Services.FirstOrDefault(s => s.Name == telemetry.ServiceName)
            : null;
        ModelEntity? model = svc is not null
            ? config.Snapshot.Models.FirstOrDefault(x => x.Enabled && x.ServiceId == svc.Id && x.Matches(modelName))
            : null;
        model ??= config.Snapshot.Models.FirstOrDefault(x => x.Enabled && x.Matches(modelName));
        if (svc is null && model is not null)
            svc = config.Snapshot.Services.FirstOrDefault(s => s.Id == model.ServiceId);

        var resolvedPrice = PricingCatalogService.Resolve(modelName, model, config.Snapshot.CatalogPrices);
        if (resolvedPrice is null)
        {
            await MarkFailedAsync(key, idempotencyKey, !string.IsNullOrEmpty(idempotencyKey), ct);
            if (telemetry is not null)
            {
                telemetry.BillingStatus = "unbilled_unknown_price";
                if (_usage is not null) await _usage.RecordAsync(telemetry);
            }
            return (false, 0, "unbilled_unknown_price");
        }

        var group = config.FindGroup(key.GroupId);
        var (_, _, rateMult) = config.ResolveRateMultiplier(uid, group, DateTime.Now);
        var svcCostMult = svc?.CostMultiplier ?? 1.0m;
        var usdToCny = _settings?.UsdToCnyRate ?? BillingPrecision.DefaultUsdToCnyRate;

        var upstreamPrice = PricingCatalogService.ResolveUpstream(model, resolvedPrice);
        var breakdown = CalculateCostBreakdown(resolvedPrice, usage, usdToCny, rateMult, svcCostMult, upstreamPrice);
        var cost = breakdown.ActualCost;

        var effectiveBillingId = string.IsNullOrEmpty(idempotencyKey)
            ? "srv-" + Guid.NewGuid().ToString("N")
            : idempotencyKey;

        // Server-generated IDs have no client replay path.
        if (string.IsNullOrEmpty(requestHash)) responseBody = null;
        UsageLogEntity? notifyLog = null;
        var result = await _writer.ExecuteAsync<(bool Charged, long Cost, string Status)>(async db =>
        {
            var existing = await db.IdempotencyRecords.SingleOrDefaultAsync(
                x => x.UserId == uid && x.ApiKeyId == key.Id && x.IdempotencyKey == effectiveBillingId, ct);
            if (existing is not null)
            {
                if (!string.IsNullOrEmpty(requestHash) && !string.IsNullOrEmpty(existing.RequestHash) &&
                    !string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
                    return (Commit: false, Result: (false, 0L, "conflict"));

                if (existing.Status == "charged")
                    return (Commit: false, Result: (true, 0L, "duplicate"));
            }

            var utcNow = DateTime.UtcNow;
            async Task<(bool Commit, (bool Charged, long Cost, string Status) Result)> RejectAsync(string status)
            {
                if (existing is { Status: "pending" })
                {
                    existing.Status = "failed";
                    existing.PendingOwner = null;
                    existing.UpdatedAt = utcNow;
                }
                if (telemetry is not null)
                {
                    telemetry.Success = false;
                    telemetry.StatusCode = "402";
                    telemetry.Error = RejectionMessage(status) ?? status;
                    telemetry.Cost = 0;
                    telemetry.UpstreamCost = breakdown.UpstreamCost;
                    telemetry.BillingStatus = status;
                    db.UsageLogs.Add(telemetry);
                    notifyLog = telemetry;
                }
                await db.SaveChangesAsync(ct);
                return (true, (false, 0, status));
            }

            // Preflight is advisory: several requests may pass it simultaneously.
            // Re-read and enforce the exact cost inside the debit transaction.
            var trackedKey = await db.ApiKeys.SingleOrDefaultAsync(x => x.Id == key.Id, ct);
            if (trackedKey is null || !trackedKey.Enabled || trackedKey.UserId != uid || trackedKey.GroupId != key.GroupId)
                return await RejectAsync("key_changed");

            bool Exceeds(long? limit, long used) => limit is > 0 && cost > limit.Value - used;
            if (Exceeds(trackedKey.QuotaLimit, trackedKey.QuotaUsed) ||
                Exceeds(trackedKey.RateLimit5h, WindowExpired(trackedKey.Window5hStart, TimeSpan.FromHours(5), utcNow) ? 0 : trackedKey.Usage5h) ||
                Exceeds(trackedKey.RateLimit1d, WindowExpired(trackedKey.Window1dStart, TimeSpan.FromDays(1), utcNow) ? 0 : trackedKey.Usage1d) ||
                Exceeds(trackedKey.RateLimit7d, WindowExpired(trackedKey.Window7dStart, TimeSpan.FromDays(7), utcNow) ? 0 : trackedKey.Usage7d))
                return await RejectAsync("quota_exceeded");

            var isSubscription = group is { IsSubscriptionType: true };
            int? subscriptionId = null;
            string billingType;

            if (isSubscription && group is not null)
            {
                var sub = await db.UserSubscriptions.SingleOrDefaultAsync(
                    x => x.UserId == uid && x.GroupId == group.Id, ct);
                if (sub is null || sub.Status != "active" || sub.ExpiresAt <= utcNow)
                    return await RejectAsync("subscription_inactive");

                var (dUsed, wUsed, mUsed, resetD, resetW, resetM) = SubscriptionService.EffectiveWindowUsages(sub, utcNow);
                if (Exceeds(group.DailyLimitCny, dUsed) || Exceeds(group.WeeklyLimitCny, wUsed) ||
                    Exceeds(group.MonthlyLimitCny, mUsed))
                    return await RejectAsync("subscription_quota_exceeded");
                if (resetD) sub.DailyWindowStart = utcNow;
                if (resetW) sub.WeeklyWindowStart = utcNow;
                if (resetM) sub.MonthlyWindowStart = utcNow;
                sub.DailyUsage = dUsed + cost;
                sub.WeeklyUsage = wUsed + cost;
                sub.MonthlyUsage = mUsed + cost;
                sub.UpdatedAt = utcNow;
                subscriptionId = sub.Id;
                billingType = "subscription";
            }
            else
            {
                var affected = await db.Database.ExecuteSqlAsync(
                    $"UPDATE Users SET Balance = Balance - {cost}, TotalSpent = TotalSpent + {cost} WHERE Id = {uid} AND Enabled = 1 AND Status = 'active' AND Balance >= {cost}",
                    ct);
                if (affected != 1)
                    return await RejectAsync("insufficient_balance");
                billingType = "balance";
            }

            // Update per-key monetary quota & sliding spend windows when tracked
            if (cost > 0)
            {
                if (trackedKey.QuotaLimit > 0)
                    trackedKey.QuotaUsed += cost;
                if (trackedKey.RateLimit5h > 0)
                {
                    if (WindowExpired(trackedKey.Window5hStart, TimeSpan.FromHours(5), utcNow))
                    {
                        trackedKey.Window5hStart = utcNow;
                        trackedKey.Usage5h = 0;
                    }
                    trackedKey.Usage5h += cost;
                }
                if (trackedKey.RateLimit1d > 0)
                {
                    if (WindowExpired(trackedKey.Window1dStart, TimeSpan.FromHours(24), utcNow))
                    {
                        trackedKey.Window1dStart = utcNow;
                        trackedKey.Usage1d = 0;
                    }
                    trackedKey.Usage1d += cost;
                }
                if (trackedKey.RateLimit7d > 0)
                {
                    if (WindowExpired(trackedKey.Window7dStart, TimeSpan.FromDays(7), utcNow))
                    {
                        trackedKey.Window7dStart = utcNow;
                        trackedKey.Usage7d = 0;
                    }
                    trackedKey.Usage7d += cost;
                }
            }

            if (existing is null)
            {
                db.IdempotencyRecords.Add(new BillingIdempotencyEntity
                {
                    UserId = uid,
                    ApiKeyId = key.Id,
                    IdempotencyKey = effectiveBillingId,
                    RequestHash = requestHash,
                    Status = "charged",
                    Cost = cost,
                    TraceRequestId = traceRequestId,
                    ResponseStatusCode = responseStatusCode,
                    ResponseContentType = responseContentType,
                    ResponseBody = responseBody,
                    CreatedAt = utcNow,
                    UpdatedAt = utcNow,
                });
            }
            else
            {
                existing.Status = "charged";
                existing.PendingOwner = null;
                existing.Cost = cost;
                if (!string.IsNullOrEmpty(requestHash)) existing.RequestHash = requestHash;
                if (!string.IsNullOrEmpty(traceRequestId)) existing.TraceRequestId = traceRequestId;
                existing.ResponseStatusCode = responseStatusCode;
                existing.ResponseContentType = responseContentType;
                existing.ResponseBody = responseBody;
                existing.UpdatedAt = utcNow;
            }

            if (billingType == "balance")
            {
                db.CreditLedger.Add(new CreditLedgerEntry
                {
                    UserId = uid,
                    AmountCents = -cost,
                    Kind = "usage",
                    Reference = effectiveBillingId,
                    Note = string.IsNullOrEmpty(traceRequestId) ? modelName : $"{modelName} ({traceRequestId})",
                });
            }

            // Failed attempts have their own diagnostics. Never turn an old
            // failure into a charged row or overwrite the successful retry.
            var log = new UsageLogEntity
            {
                UserId = uid,
                ApiKeyId = key.Id,
                ApiKeyName = key.Name,
                Model = modelName,
                UpstreamModel = telemetry?.UpstreamModel ?? model?.ResolveUpstreamModel() ?? "",
                ProviderType = telemetry?.ProviderType ?? svc?.ProviderType ?? "",
                ServiceName = telemetry?.ServiceName ?? svc?.Name ?? "",
                PromptTokens = usage.PromptTokens,
                CompletionTokens = usage.CompletionTokens,
                TotalTokens = effectiveTotal,
                ReasoningTokens = Math.Max(usage.ReasoningTokens, telemetry?.ReasoningTokens ?? 0),
                CacheCreationTokens = Math.Max(usage.CacheCreationInputTokens, telemetry?.CacheCreationTokens ?? 0),
                CacheReadTokens = Math.Max(usage.CacheReadInputTokens, telemetry?.CacheReadTokens ?? 0),
                CacheHit = usage.CacheReadInputTokens > 0 || (telemetry?.CacheHit ?? false),
                LatencyMs = telemetry?.LatencyMs ?? 0,
                TtftMs = telemetry?.TtftMs ?? 0,
                Stream = telemetry?.Stream ?? false,
                SessionId = telemetry?.SessionId ?? "",
                PromptPreview = telemetry?.PromptPreview ?? "",
                ResponsePreview = telemetry?.ResponsePreview ?? "",
                Cost = cost,
                BaseCost = breakdown.BaseCost,
                UpstreamCost = breakdown.UpstreamCost,
                InputCost = breakdown.InputCost,
                OutputCost = breakdown.OutputCost,
                CacheCreationCost = breakdown.CacheCreationCost,
                CacheReadCost = breakdown.CacheReadCost,
                ReasoningCost = breakdown.ReasoningCost,
                RateMultiplier = breakdown.RateMultiplier,
                ServiceCostMultiplier = breakdown.ServiceCostMultiplier,
                GroupId = group?.Id,
                GroupName = group?.Name ?? "",
                SubscriptionId = subscriptionId,
                BillingType = billingType,
                LongContextApplied = breakdown.LongContextApplied,
                UsdToCnyRate = breakdown.UsdToCnyRate,
                RequestId = traceRequestId,
                IdempotencyKey = effectiveBillingId,
                RequestHash = requestHash,
                BillingStatus = "charged",
                Success = true,
                StatusCode = "200",
            };
            db.UsageLogs.Add(log);
            notifyLog = log;

            await db.SaveChangesAsync(ct);
            return (Commit: true, Result: (true, cost, "charged"));
        }, ct);

        if (notifyLog is not null)
            _usage?.Notify(notifyLog);

        return result;
    }
}
