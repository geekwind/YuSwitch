using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using YuSwitch.Data;
using YuSwitch.Data.Entities;
using YuSwitch.Services;

namespace YuSwitch.Endpoints;

internal static class AdminBillingEndpoints
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static void Map(RouteGroupBuilder g)
    {
        // Global Model Pricing Catalog
        g.MapGet("/pricing-catalog", ListCatalog);
        g.MapPost("/pricing-catalog", UpsertCatalog);
        g.MapPut("/pricing-catalog/{id:int}", UpdateCatalog);
        g.MapDelete("/pricing-catalog/{id:int}", DeleteCatalog);
        g.MapPost("/pricing-catalog/import-litellm", ImportLiteLlm);

        // Groups & User Group Rate Multipliers
        g.MapGet("/groups", ListGroups);
        g.MapPost("/groups", CreateGroup);
        g.MapPut("/groups/{id:int}", UpdateGroup);
        g.MapDelete("/groups/{id:int}", DeleteGroup);
        g.MapGet("/groups/{id:int}/user-rates", ListUserGroupRates);
        g.MapPut("/groups/{id:int}/user-rates", UpsertUserGroupRate);

        // Subscription Plans & User Subscriptions
        g.MapGet("/subscription-plans", ListPlans);
        g.MapPost("/subscription-plans", CreatePlan);
        g.MapPut("/subscription-plans/{id:int}", UpdatePlan);
        g.MapDelete("/subscription-plans/{id:int}", DeletePlan);

        g.MapGet("/users/{id:int}/subscriptions", ListUserSubscriptions);
        g.MapPost("/users/{id:int}/subscriptions", AssignUserSubscription);
        g.MapPost("/subscriptions/{id:int}/reset", ResetSubscriptionUsage);
        g.MapPut("/subscriptions/{id:int}/status", SetSubscriptionStatus);

        // Agent Profit & Margin Analytics
        g.MapGet("/profit-stats", GetProfitStats);
    }

    private static IResult ValidationError(Dictionary<string, string> errors) =>
        Results.Json(new { errors }, JsonOpts, statusCode: 400);

    // --- Global Pricing Catalog ---

    private static async Task<IResult> ListCatalog(
        [FromServices] IDbContextFactory<AppDbContext> dbf, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var rows = await db.ModelCatalog.AsNoTracking().OrderBy(x => x.ModelName).ToListAsync(ct);
        return Results.Json(rows, JsonOpts);
    }

    private static Dictionary<string, string> ValidateCatalog(ModelPriceEntity m)
    {
        var errs = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(m.ModelName)) errs["modelName"] = "模型名称不能为空";
        if (m.InputPricePer1M < 0) errs["inputPricePer1M"] = "输入单价不能为负";
        if (m.OutputPricePer1M < 0) errs["outputPricePer1M"] = "输出单价不能为负";
        if (m.CacheReadPricePer1M < 0) errs["cacheReadPricePer1M"] = "缓存读单价不能为负";
        if (m.CacheCreationPricePer1M < 0) errs["cacheCreationPricePer1M"] = "缓存写单价不能为负";
        if (m.ReasoningPricePer1M < 0) errs["reasoningPricePer1M"] = "推理单价不能为负";
        if (m.PricePerImage < 0) errs["pricePerImage"] = "图片单价不能为负";
        if (m.PricePer1MChars < 0) errs["pricePer1MChars"] = "语音字符单价不能为负";
        if (m.PricePerAudioMinute < 0) errs["pricePerAudioMinute"] = "音频分钟单价不能为负";
        if (m.LongContextThreshold < 0) errs["longContextThreshold"] = "长上下文阈值不能为负";
        return errs;
    }

    private static void ApplyCatalogFields(ModelPriceEntity target, ModelPriceEntity src)
    {
        target.ModelName = src.ModelName.Trim();
        target.Currency = string.IsNullOrWhiteSpace(src.Currency) ? "USD" : src.Currency.Trim().ToUpperInvariant();
        target.InputPricePer1M = src.InputPricePer1M;
        target.OutputPricePer1M = src.OutputPricePer1M;
        target.CacheReadPricePer1M = src.CacheReadPricePer1M;
        target.CacheCreationPricePer1M = src.CacheCreationPricePer1M;
        target.ReasoningPricePer1M = src.ReasoningPricePer1M;
        target.PricePerImage = Math.Max(0m, src.PricePerImage);
        target.PricePer1MChars = Math.Max(0m, src.PricePer1MChars);
        target.PricePerAudioMinute = Math.Max(0m, src.PricePerAudioMinute);
        target.LongContextThreshold = Math.Max(0, src.LongContextThreshold);
        target.LongContextInputMultiplier = src.LongContextInputMultiplier > 0 ? src.LongContextInputMultiplier : 1.0m;
        target.LongContextOutputMultiplier = src.LongContextOutputMultiplier > 0 ? src.LongContextOutputMultiplier : 1.0m;
        target.UpdatedAt = DateTime.UtcNow;
    }

    private static async Task<IResult> UpsertCatalog(
        [FromBody] ModelPriceEntity body,
        [FromServices] IDbContextFactory<AppDbContext> dbf,
        [FromServices] ConfigService config,
        CancellationToken ct)
    {
        var errs = ValidateCatalog(body);
        if (errs.Count > 0) return ValidationError(errs);

        await using var db = await dbf.CreateDbContextAsync(ct);
        var name = body.ModelName.Trim();
        var existing = await db.ModelCatalog.FirstOrDefaultAsync(x => x.ModelName == name, ct);
        if (existing is null)
        {
            existing = new ModelPriceEntity();
            ApplyCatalogFields(existing, body);
            db.ModelCatalog.Add(existing);
        }
        else
        {
            ApplyCatalogFields(existing, body);
        }
        await db.SaveChangesAsync(ct);
        await config.ReloadAsync(ct);
        return Results.Json(existing, JsonOpts);
    }

    private static async Task<IResult> UpdateCatalog(
        int id,
        [FromBody] ModelPriceEntity body,
        [FromServices] IDbContextFactory<AppDbContext> dbf,
        [FromServices] ConfigService config,
        CancellationToken ct)
    {
        var errs = ValidateCatalog(body);
        if (errs.Count > 0) return ValidationError(errs);

        await using var db = await dbf.CreateDbContextAsync(ct);
        var existing = await db.ModelCatalog.FindAsync(new object[] { id }, ct);
        if (existing is null) return Results.NotFound();
        ApplyCatalogFields(existing, body);
        await db.SaveChangesAsync(ct);
        await config.ReloadAsync(ct);
        return Results.Json(existing, JsonOpts);
    }

    private static async Task<IResult> DeleteCatalog(
        int id,
        [FromServices] IDbContextFactory<AppDbContext> dbf,
        [FromServices] ConfigService config,
        CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var existing = await db.ModelCatalog.FindAsync(new object[] { id }, ct);
        if (existing is null) return Results.NotFound();
        db.ModelCatalog.Remove(existing);
        await db.SaveChangesAsync(ct);
        await config.ReloadAsync(ct);
        return Results.Ok();
    }

    private sealed record ImportLiteLlmBody(string Json, bool Overwrite = true);

    private static async Task<IResult> ImportLiteLlm(
        [FromBody] ImportLiteLlmBody body,
        [FromServices] IDbContextFactory<AppDbContext> dbf,
        [FromServices] ConfigService config,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Json))
            return ValidationError(new() { ["json"] = "JSON 内容不能为空" });
        try
        {
            var (added, updated, skipped) = await PricingCatalogService.ImportLiteLlmJsonAsync(dbf, body.Json, body.Overwrite, ct);
            await config.ReloadAsync(ct);
            return Results.Json(new { ok = true, added, updated, skipped }, JsonOpts);
        }
        catch (Exception ex)
        {
            return ValidationError(new() { ["json"] = $"解析失败：{ex.Message}" });
        }
    }

    // --- Groups & User Rates ---

    private sealed record GroupBody(
        string Name,
        string? Description,
        bool Enabled = true,
        decimal RateMultiplier = 1.0m,
        bool PeakRateEnabled = false,
        string? PeakStart = "",
        string? PeakEnd = "",
        decimal PeakRateMultiplier = 1.0m,
        string SubscriptionType = "standard",
        decimal? DailyLimitYuan = null,
        decimal? WeeklyLimitYuan = null,
        decimal? MonthlyLimitYuan = null,
        int DefaultValidityDays = 30,
        List<int>? ServiceIds = null,
        bool IsExclusive = false,
        int RpmLimit = 0,
        bool ProfitControlEnabled = false,
        decimal ProfitMinMargin = 0m,
        decimal ProfitSafetyBuffer = 0m);

    private static async Task<IResult> ListGroups(
        [FromServices] IDbContextFactory<AppDbContext> dbf, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var groups = await db.Groups.AsNoTracking().OrderBy(g => g.Id).ToListAsync(ct);
        var keyCounts = await db.ApiKeys.AsNoTracking()
            .Where(k => k.GroupId != null)
            .GroupBy(k => k.GroupId!.Value)
            .Select(g => new { GroupId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.GroupId, x => x.Count, ct);
        var subCounts = await db.UserSubscriptions.AsNoTracking()
            .Where(s => s.Status == "active")
            .GroupBy(s => s.GroupId)
            .Select(g => new { GroupId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.GroupId, x => x.Count, ct);

        var rows = groups.Select(g => new
        {
            g.Id,
            g.Name,
            g.Description,
            g.Enabled,
            g.RateMultiplier,
            g.PeakRateEnabled,
            g.PeakStart,
            g.PeakEnd,
            g.PeakRateMultiplier,
            g.SubscriptionType,
            DailyLimitYuan = g.DailyLimitCny is { } d ? BillingPrecision.ToCny(d) : (decimal?)null,
            WeeklyLimitYuan = g.WeeklyLimitCny is { } w ? BillingPrecision.ToCny(w) : (decimal?)null,
            MonthlyLimitYuan = g.MonthlyLimitCny is { } m ? BillingPrecision.ToCny(m) : (decimal?)null,
            g.DailyLimitCny,
            g.WeeklyLimitCny,
            g.MonthlyLimitCny,
            g.DefaultValidityDays,
            ServiceIds = g.GetAllowedServiceIds().OrderBy(x => x).ToList(),
            g.IsExclusive,
            g.RpmLimit,
            g.ProfitControlEnabled,
            g.ProfitMinMargin,
            g.ProfitSafetyBuffer,
            ApiKeyCount = keyCounts.TryGetValue(g.Id, out var kc) ? kc : 0,
            ActiveSubCount = subCounts.TryGetValue(g.Id, out var sc) ? sc : 0,
        });
        return Results.Json(rows, JsonOpts);
    }

    private static Dictionary<string, string> ValidateGroup(GroupBody b)
    {
        var errs = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(b.Name)) errs["name"] = "分组名称不能为空";
        if (b.RateMultiplier < 0) errs["rateMultiplier"] = "倍率不能为负数";
        if (b.PeakRateMultiplier < 0) errs["peakRateMultiplier"] = "高峰倍率不能为负数";
        if (b.ProfitMinMargin < 0 || b.ProfitMinMargin >= 1) errs["profitMinMargin"] = "毛利率需在 0 到 1 之间";
        if (b.ProfitSafetyBuffer < 0 || b.ProfitSafetyBuffer >= 1) errs["profitSafetyBuffer"] = "安全缓冲需在 0 到 1 之间";
        if (b.ProfitMinMargin + b.ProfitSafetyBuffer >= 1) errs["profitMinMargin"] = "毛利率与安全缓冲之和必须小于 1";
        var subType = (b.SubscriptionType ?? "standard").Trim().ToLowerInvariant();
        if (subType is not ("standard" or "subscription")) errs["subscriptionType"] = "计费模式仅支持 standard / subscription";
        return errs;
    }

    private static void ApplyGroupFields(GroupEntity target, GroupBody b)
    {
        target.Name = b.Name.Trim();
        target.Description = b.Description?.Trim() ?? "";
        target.Enabled = b.Enabled;
        target.RateMultiplier = b.RateMultiplier;
        target.PeakRateEnabled = b.PeakRateEnabled;
        target.PeakStart = b.PeakStart?.Trim() ?? "";
        target.PeakEnd = b.PeakEnd?.Trim() ?? "";
        target.PeakRateMultiplier = b.PeakRateMultiplier >= 0 ? b.PeakRateMultiplier : 1.0m;
        target.SubscriptionType = (b.SubscriptionType ?? "standard").Trim().ToLowerInvariant();
        target.DailyLimitCny = BillingPrecision.ToAtomicCnyNullable(b.DailyLimitYuan);
        target.WeeklyLimitCny = BillingPrecision.ToAtomicCnyNullable(b.WeeklyLimitYuan);
        target.MonthlyLimitCny = BillingPrecision.ToAtomicCnyNullable(b.MonthlyLimitYuan);
        target.DefaultValidityDays = Math.Clamp(b.DefaultValidityDays <= 0 ? 30 : b.DefaultValidityDays, 1, 36500);
        target.ServiceIdsJson = JsonSerializer.Serialize(b.ServiceIds?.Where(x => x > 0).Distinct().ToList() ?? new List<int>());
        target.IsExclusive = b.IsExclusive;
        target.RpmLimit = Math.Max(0, b.RpmLimit);
        target.ProfitControlEnabled = b.ProfitControlEnabled;
        target.ProfitMinMargin = b.ProfitMinMargin;
        target.ProfitSafetyBuffer = b.ProfitSafetyBuffer;
        target.UpdatedAt = DateTime.UtcNow;
    }

    private static async Task<IResult> CreateGroup(
        [FromBody] GroupBody body,
        [FromServices] IDbContextFactory<AppDbContext> dbf,
        [FromServices] ConfigService config,
        CancellationToken ct)
    {
        var errs = ValidateGroup(body);
        if (errs.Count > 0) return ValidationError(errs);

        await using var db = await dbf.CreateDbContextAsync(ct);
        var name = body.Name.Trim();
        if (await db.Groups.AnyAsync(g => g.Name == name, ct))
            return ValidationError(new() { ["name"] = "该分组名称已存在" });

        var g = new GroupEntity { CreatedAt = DateTime.UtcNow };
        ApplyGroupFields(g, body);
        db.Groups.Add(g);
        await db.SaveChangesAsync(ct);
        await config.ReloadAsync(ct);
        return Results.Json(g, JsonOpts, statusCode: 201);
    }

    private static async Task<IResult> UpdateGroup(
        int id,
        [FromBody] GroupBody body,
        [FromServices] IDbContextFactory<AppDbContext> dbf,
        [FromServices] ConfigService config,
        CancellationToken ct)
    {
        var errs = ValidateGroup(body);
        if (errs.Count > 0) return ValidationError(errs);

        await using var db = await dbf.CreateDbContextAsync(ct);
        var existing = await db.Groups.FindAsync(new object[] { id }, ct);
        if (existing is null) return Results.NotFound();
        var name = body.Name.Trim();
        if (await db.Groups.AnyAsync(g => g.Id != id && g.Name == name, ct))
            return ValidationError(new() { ["name"] = "该分组名称已存在" });
        ApplyGroupFields(existing, body);
        await db.SaveChangesAsync(ct);
        await config.ReloadAsync(ct);
        return Results.Json(existing, JsonOpts);
    }

    private static async Task<IResult> DeleteGroup(
        int id,
        [FromServices] IDbContextFactory<AppDbContext> dbf,
        [FromServices] ConfigService config,
        CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var existing = await db.Groups.FindAsync(new object[] { id }, ct);
        if (existing is null) return Results.NotFound();
        await db.ApiKeys.Where(k => k.GroupId == id).ExecuteUpdateAsync(s => s.SetProperty(k => k.GroupId, (int?)null), ct);
        db.Groups.Remove(existing);
        await db.SaveChangesAsync(ct);
        await config.ReloadAsync(ct);
        return Results.Ok();
    }

    private static async Task<IResult> ListUserGroupRates(
        int id,
        [FromServices] IDbContextFactory<AppDbContext> dbf,
        CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var users = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.Email, ct);
        var rates = await db.UserGroupRates.AsNoTracking().Where(r => r.GroupId == id).ToListAsync(ct);
        return Results.Json(rates.Select(r => new
        {
            r.Id,
            r.UserId,
            UserEmail = users.TryGetValue(r.UserId, out var em) ? em : $"用户 #{r.UserId}",
            r.GroupId,
            r.RateMultiplier,
            r.UpdatedAt,
        }), JsonOpts);
    }

    private sealed record UserGroupRateBody(int UserId, decimal? RateMultiplier);

    private static async Task<IResult> UpsertUserGroupRate(
        int id,
        [FromBody] UserGroupRateBody body,
        [FromServices] IDbContextFactory<AppDbContext> dbf,
        [FromServices] ConfigService config,
        CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        if (!await db.Groups.AnyAsync(g => g.Id == id, ct)) return Results.NotFound();
        if (!await db.Users.AnyAsync(u => u.Id == body.UserId, ct))
            return ValidationError(new() { ["userId"] = "用户不存在" });

        var existing = await db.UserGroupRates.SingleOrDefaultAsync(r => r.UserId == body.UserId && r.GroupId == id, ct);
        if (body.RateMultiplier is not { } rate)
        {
            if (existing is not null)
            {
                db.UserGroupRates.Remove(existing);
                await db.SaveChangesAsync(ct);
                await config.ReloadAsync(ct);
            }
            return Results.Ok(new { removed = true });
        }
        if (rate < 0) return ValidationError(new() { ["rateMultiplier"] = "倍率不能为负数" });

        if (existing is null)
        {
            existing = new UserGroupRateEntity
            {
                UserId = body.UserId,
                GroupId = id,
                RateMultiplier = rate,
                UpdatedAt = DateTime.UtcNow,
            };
            db.UserGroupRates.Add(existing);
        }
        else
        {
            existing.RateMultiplier = rate;
            existing.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        await config.ReloadAsync(ct);
        return Results.Json(existing, JsonOpts);
    }

    // --- Subscription Plans & User Subscriptions ---

    private sealed record PlanBody(
        int GroupId,
        string Name,
        string? Description,
        decimal PriceYuan,
        int ValidityDays = 30,
        bool ForSale = true,
        int SortOrder = 0);

    private static async Task<IResult> ListPlans(
        [FromServices] IDbContextFactory<AppDbContext> dbf, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var groups = await db.Groups.AsNoTracking().ToDictionaryAsync(g => g.Id, ct);
        var plans = await db.SubscriptionPlans.AsNoTracking().OrderBy(p => p.SortOrder).ThenBy(p => p.Id).ToListAsync(ct);
        return Results.Json(plans.Select(p =>
        {
            groups.TryGetValue(p.GroupId, out var g);
            return new
            {
                p.Id,
                p.GroupId,
                GroupName = g?.Name ?? "",
                p.Name,
                p.Description,
                p.PriceCny,
                PriceYuan = BillingPrecision.ToCny(p.PriceCny),
                p.ValidityDays,
                p.ForSale,
                p.SortOrder,
                DailyLimitYuan = g?.DailyLimitCny is { } d ? BillingPrecision.ToCny(d) : (decimal?)null,
                WeeklyLimitYuan = g?.WeeklyLimitCny is { } w ? BillingPrecision.ToCny(w) : (decimal?)null,
                MonthlyLimitYuan = g?.MonthlyLimitCny is { } m ? BillingPrecision.ToCny(m) : (decimal?)null,
            };
        }), JsonOpts);
    }

    private static async Task<IResult> CreatePlan(
        [FromBody] PlanBody body,
        [FromServices] IDbContextFactory<AppDbContext> dbf,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Name))
            return ValidationError(new() { ["name"] = "套餐名称不能为空" });
        if (body.PriceYuan < 0)
            return ValidationError(new() { ["priceYuan"] = "价格不能为负" });

        await using var db = await dbf.CreateDbContextAsync(ct);
        var grp = await db.Groups.AsNoTracking().SingleOrDefaultAsync(g => g.Id == body.GroupId, ct);
        if (grp is null || !grp.IsSubscriptionType)
            return ValidationError(new() { ["groupId"] = "请选择一个计费模式为 subscription（订阅套餐）的分组" });

        var plan = new SubscriptionPlanEntity
        {
            GroupId = body.GroupId,
            Name = body.Name.Trim(),
            Description = body.Description?.Trim() ?? "",
            PriceCny = BillingPrecision.ToAtomicCny(body.PriceYuan),
            ValidityDays = Math.Clamp(body.ValidityDays <= 0 ? 30 : body.ValidityDays, 1, 36500),
            ForSale = body.ForSale,
            SortOrder = body.SortOrder,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.SubscriptionPlans.Add(plan);
        await db.SaveChangesAsync(ct);
        return Results.Json(plan, JsonOpts, statusCode: 201);
    }

    private static async Task<IResult> UpdatePlan(
        int id,
        [FromBody] PlanBody body,
        [FromServices] IDbContextFactory<AppDbContext> dbf,
        CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var plan = await db.SubscriptionPlans.FindAsync(new object[] { id }, ct);
        if (plan is null) return Results.NotFound();
        if (string.IsNullOrWhiteSpace(body.Name))
            return ValidationError(new() { ["name"] = "套餐名称不能为空" });
        var grp = await db.Groups.AsNoTracking().SingleOrDefaultAsync(g => g.Id == body.GroupId, ct);
        if (grp is null || !grp.IsSubscriptionType)
            return ValidationError(new() { ["groupId"] = "请选择订阅类型分组" });

        plan.GroupId = body.GroupId;
        plan.Name = body.Name.Trim();
        plan.Description = body.Description?.Trim() ?? "";
        plan.PriceCny = BillingPrecision.ToAtomicCny(Math.Max(0m, body.PriceYuan));
        plan.ValidityDays = Math.Clamp(body.ValidityDays <= 0 ? 30 : body.ValidityDays, 1, 36500);
        plan.ForSale = body.ForSale;
        plan.SortOrder = body.SortOrder;
        plan.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.Json(plan, JsonOpts);
    }

    private static async Task<IResult> DeletePlan(
        int id, [FromServices] IDbContextFactory<AppDbContext> dbf, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var plan = await db.SubscriptionPlans.FindAsync(new object[] { id }, ct);
        if (plan is null) return Results.NotFound();
        db.SubscriptionPlans.Remove(plan);
        await db.SaveChangesAsync(ct);
        return Results.Ok();
    }

    private static async Task<IResult> ListUserSubscriptions(
        int id, [FromServices] IDbContextFactory<AppDbContext> dbf, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var groups = await db.Groups.AsNoTracking().ToDictionaryAsync(g => g.Id, ct);
        var subs = await db.UserSubscriptions.AsNoTracking()
            .Where(s => s.UserId == id)
            .OrderByDescending(s => s.ExpiresAt)
            .ToListAsync(ct);
        var now = DateTime.UtcNow;
        return Results.Json(subs.Select(s =>
        {
            groups.TryGetValue(s.GroupId, out var g);
            var (dUsed, wUsed, mUsed, _, _, _) = SubscriptionService.EffectiveWindowUsages(s, now);
            return new
            {
                s.Id,
                s.UserId,
                s.GroupId,
                GroupName = g?.Name ?? $"分组 #{s.GroupId}",
                s.PlanId,
                StartsAt = DateTime.SpecifyKind(s.StartsAt, DateTimeKind.Utc),
                ExpiresAt = DateTime.SpecifyKind(s.ExpiresAt, DateTimeKind.Utc),
                EffectiveStatus = s.Status == "active" && s.ExpiresAt <= now ? "expired" : s.Status,
                s.Status,
                DailyUsage = dUsed,
                WeeklyUsage = wUsed,
                MonthlyUsage = mUsed,
                DailyLimitCny = g?.DailyLimitCny,
                WeeklyLimitCny = g?.WeeklyLimitCny,
                MonthlyLimitCny = g?.MonthlyLimitCny,
                s.Notes,
            };
        }), JsonOpts);
    }

    private sealed record AssignSubBody(int GroupId, int ValidityDays = 30, string? Notes = null);

    private static async Task<IResult> AssignUserSubscription(
        int id,
        [FromBody] AssignSubBody body,
        [FromServices] SubscriptionService subs,
        CancellationToken ct)
    {
        try
        {
            var sub = await subs.AssignOrExtendAsync(id, body.GroupId, body.ValidityDays, body.Notes, ct: ct);
            return Results.Json(sub, JsonOpts);
        }
        catch (Exception ex)
        {
            return ValidationError(new() { ["groupId"] = ex.Message });
        }
    }

    private sealed record ResetSubBody(bool ResetDaily = true, bool ResetWeekly = true, bool ResetMonthly = true);

    private static async Task<IResult> ResetSubscriptionUsage(
        int id,
        [FromBody] ResetSubBody body,
        [FromServices] SubscriptionService subs,
        CancellationToken ct)
    {
        var updated = await subs.ResetUsageAsync(id, body.ResetDaily, body.ResetWeekly, body.ResetMonthly, ct);
        return updated is null ? Results.NotFound() : Results.Json(updated, JsonOpts);
    }

    private sealed record SetSubStatusBody(string Status);

    private static async Task<IResult> SetSubscriptionStatus(
        int id,
        [FromBody] SetSubStatusBody body,
        [FromServices] IDbContextFactory<AppDbContext> dbf,
        CancellationToken ct)
    {
        var st = body.Status?.Trim().ToLowerInvariant() ?? "";
        if (st is not ("active" or "suspended" or "revoked"))
            return ValidationError(new() { ["status"] = "状态仅支持 active / suspended / revoked" });
        await using var db = await dbf.CreateDbContextAsync(ct);
        var sub = await db.UserSubscriptions.FindAsync(new object[] { id }, ct);
        if (sub is null) return Results.NotFound();
        sub.Status = st;
        sub.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.Json(sub, JsonOpts);
    }

    // --- Agent Profit & Margin Analytics ---

    private sealed record ProfitAggregate(
        string Key,
        int Requests,
        long TotalTokens,
        long BilledValue,
        long UpstreamCost,
        long Profit,
        decimal MarginPct,
        decimal? ConfiguredCostMultiplier,
        decimal AvgSalePer1MCny,
        decimal AvgUpstreamPer1MCny);

    private static async Task<IResult> GetProfitStats(
        [FromQuery] int? hours,
        [FromQuery] string? service,
        [FromQuery] string? model,
        [FromQuery] int? groupId,
        [FromQuery] string? billingType,
        [FromServices] IDbContextFactory<AppDbContext> dbf,
        CancellationToken ct)
    {
        var h = hours ?? 168;
        if (h < 0) h = 0;

        await using var db = await dbf.CreateDbContextAsync(ct);
        var q = db.UsageLogs.AsNoTracking()
            .Where(l => l.BillingStatus == "charged");

        if (h > 0)
        {
            var sinceLocal = DateTime.Now.AddHours(-h);
            q = q.Where(l => l.Timestamp >= sinceLocal);
        }
        if (!string.IsNullOrWhiteSpace(service))
            q = q.Where(l => l.ServiceName == service.Trim());
        if (!string.IsNullOrWhiteSpace(model))
            q = q.Where(l => l.Model == model.Trim());
        if (groupId is int gid)
            q = q.Where(l => l.GroupId == gid);
        if (!string.IsNullOrWhiteSpace(billingType))
        {
            var bt = billingType.Trim().ToLowerInvariant();
            q = q.Where(l => l.BillingType == bt);
        }

        var rows = await q
            .OrderByDescending(l => l.Id)
            .Select(l => new
            {
                l.Id,
                l.Timestamp,
                l.ServiceName,
                l.Model,
                l.UserId,
                l.GroupId,
                l.GroupName,
                l.BillingType,
                l.PromptTokens,
                l.CompletionTokens,
                l.TotalTokens,
                l.CacheCreationTokens,
                l.CacheReadTokens,
                l.Cost,
                l.BaseCost,
                l.UpstreamCost,
                l.RateMultiplier,
                l.ServiceCostMultiplier,
            })
            .ToListAsync(ct);

        // Cash paid for subscription plans in the same window
        var subLedgerQ = db.CreditLedger.AsNoTracking()
            .Where(x => x.Kind == "subscription");
        if (h > 0)
        {
            var sinceUtc = DateTime.UtcNow.AddHours(-h);
            subLedgerQ = subLedgerQ.Where(x => x.CreatedAt >= sinceUtc);
        }
        var subPurchaseRaw = await subLedgerQ.SumAsync(x => (long?)x.AmountCents, ct) ?? 0L;
        var subscriptionPurchaseRevenue = Math.Max(0L, -subPurchaseRaw);

        var serviceMultMap = await db.Services.AsNoTracking()
            .ToDictionaryAsync(s => s.Name, s => s.CostMultiplier, StringComparer.OrdinalIgnoreCase, ct);
        var userMap = await db.Users.AsNoTracking()
            .Select(u => new { u.Id, u.Email, u.Username })
            .ToDictionaryAsync(u => u.Id, ct);
        var groupList = await db.Groups.AsNoTracking()
            .OrderBy(g => g.Name)
            .Select(g => new { g.Id, g.Name, g.SubscriptionType, g.RateMultiplier })
            .ToListAsync(ct);

        long balanceRevenue = 0, balanceUpstreamCost = 0;
        long subUsageValue = 0, subUpstreamCost = 0;
        long totalTokens = 0, lossAmount = 0;
        int balanceCount = 0, subCount = 0, lossCount = 0, equalCostCount = 0;

        foreach (var r in rows)
        {
            totalTokens += r.TotalTokens;
            if (string.Equals(r.BillingType, "subscription", StringComparison.OrdinalIgnoreCase))
            {
                subCount++;
                subUsageValue += r.Cost;
                subUpstreamCost += r.UpstreamCost;
            }
            else
            {
                balanceCount++;
                balanceRevenue += r.Cost;
                balanceUpstreamCost += r.UpstreamCost;
            }

            if (r.Cost < r.UpstreamCost)
            {
                lossCount++;
                lossAmount += r.UpstreamCost - r.Cost;
            }
            if (r.UpstreamCost == r.BaseCost && r.ServiceCostMultiplier == 1.0m)
                equalCostCount++;
        }

        var billedValue = balanceRevenue + subUsageValue;
        var totalUpstream = balanceUpstreamCost + subUpstreamCost;
        var cashRevenue = balanceRevenue + subscriptionPurchaseRevenue;
        var balanceProfit = balanceRevenue - balanceUpstreamCost;
        var cashProfit = cashRevenue - totalUpstream;
        var perCallProfit = billedValue - totalUpstream;

        static decimal MarginPct(long profit, long revenue) =>
            revenue > 0 ? decimal.Round(profit * 100m / revenue, 2, MidpointRounding.AwayFromZero) : 0m;

        static decimal Per1MCny(long atomicCny, long tokens) =>
            tokens > 0
                ? decimal.Round((BillingPrecision.ToCny(atomicCny) / tokens) * 1_000_000m, 4, MidpointRounding.AwayFromZero)
                : 0m;

        ProfitAggregate BuildAgg(
            string key,
            IEnumerable<(int Tokens, long Cost, long UpstreamCost)> items,
            decimal? costMult = null)
        {
            int count = 0;
            long toks = 0, rev = 0, up = 0;
            foreach (var it in items)
            {
                count++;
                toks += it.Tokens;
                rev += it.Cost;
                up += it.UpstreamCost;
            }
            var profit = rev - up;
            return new ProfitAggregate(
                key, count, toks, rev, up, profit,
                MarginPct(profit, rev),
                costMult,
                Per1MCny(rev, toks),
                Per1MCny(up, toks));
        }

        var byService = rows
            .GroupBy(r => string.IsNullOrWhiteSpace(r.ServiceName) ? "(未知服务商)" : r.ServiceName)
            .Select(g => BuildAgg(
                g.Key,
                g.Select(x => (x.TotalTokens, x.Cost, x.UpstreamCost)),
                serviceMultMap.TryGetValue(g.Key, out var cm) ? cm : null))
            .OrderByDescending(x => x.Profit)
            .ToList();

        var byModel = rows
            .GroupBy(r => string.IsNullOrWhiteSpace(r.Model) ? "(未知模型)" : r.Model)
            .Select(g => BuildAgg(
                g.Key,
                g.Select(x => (x.TotalTokens, x.Cost, x.UpstreamCost))))
            .OrderByDescending(x => x.Profit)
            .ToList();

        var byGroup = rows
            .GroupBy(r => new { r.GroupId, Name = string.IsNullOrWhiteSpace(r.GroupName) ? "(默认/未分组)" : r.GroupName })
            .Select(g =>
            {
                long rev = 0, up = 0, toks = 0;
                int cnt = 0;
                foreach (var x in g) { cnt++; toks += x.TotalTokens; rev += x.Cost; up += x.UpstreamCost; }
                var prof = rev - up;
                var meta = g.Key.GroupId is int idVal ? groupList.FirstOrDefault(gr => gr.Id == idVal) : null;
                return new
                {
                    g.Key.GroupId,
                    GroupName = g.Key.Name,
                    SubscriptionType = meta?.SubscriptionType ?? "standard",
                    Requests = cnt,
                    TotalTokens = toks,
                    BilledValue = rev,
                    UpstreamCost = up,
                    Profit = prof,
                    MarginPct = MarginPct(prof, rev),
                };
            })
            .OrderByDescending(x => x.Profit)
            .ToList();

        var byUser = rows
            .Where(r => r.UserId is not null)
            .GroupBy(r => r.UserId!.Value)
            .Select(g =>
            {
                long balRev = 0, subVal = 0, up = 0, toks = 0;
                int cnt = 0;
                foreach (var x in g)
                {
                    cnt++;
                    toks += x.TotalTokens;
                    up += x.UpstreamCost;
                    if (string.Equals(x.BillingType, "subscription", StringComparison.OrdinalIgnoreCase))
                        subVal += x.Cost;
                    else
                        balRev += x.Cost;
                }
                var rev = balRev + subVal;
                var prof = rev - up;
                userMap.TryGetValue(g.Key, out var u);
                return new
                {
                    UserId = g.Key,
                    Email = u?.Email ?? $"user#{g.Key}",
                    Username = u?.Username ?? "",
                    Requests = cnt,
                    TotalTokens = toks,
                    BalanceRevenue = balRev,
                    SubscriptionUsageValue = subVal,
                    BilledValue = rev,
                    UpstreamCost = up,
                    Profit = prof,
                    MarginPct = MarginPct(prof, rev),
                };
            })
            .OrderByDescending(x => x.Profit)
            .Take(50)
            .ToList();

        var hourlyBucket = h is > 0 and <= 48;
        var timeline = rows
            .GroupBy(r => hourlyBucket
                ? new DateTime(r.Timestamp.Year, r.Timestamp.Month, r.Timestamp.Day, r.Timestamp.Hour, 0, 0)
                : new DateTime(r.Timestamp.Year, r.Timestamp.Month, r.Timestamp.Day))
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                long rev = 0, up = 0;
                int cnt = 0;
                foreach (var x in g) { cnt++; rev += x.Cost; up += x.UpstreamCost; }
                var prof = rev - up;
                return new
                {
                    Bucket = hourlyBucket ? g.Key.ToString("MM-dd HH:00") : g.Key.ToString("yyyy-MM-dd"),
                    Requests = cnt,
                    BilledValue = rev,
                    UpstreamCost = up,
                    Profit = prof,
                };
            })
            .ToList();

        var recentMarginCalls = rows
            .Select(r =>
            {
                var prof = r.Cost - r.UpstreamCost;
                userMap.TryGetValue(r.UserId ?? 0, out var u);
                return new
                {
                    r.Id,
                    Timestamp = DateTime.SpecifyKind(r.Timestamp, DateTimeKind.Local),
                    r.ServiceName,
                    r.Model,
                    UserEmail = u?.Email ?? "",
                    r.GroupName,
                    r.BillingType,
                    r.TotalTokens,
                    r.Cost,
                    r.BaseCost,
                    r.UpstreamCost,
                    Profit = prof,
                    MarginPct = MarginPct(prof, r.Cost),
                    r.RateMultiplier,
                    r.ServiceCostMultiplier,
                };
            })
            .OrderBy(x => x.Profit < 0 ? 0 : 1)
            .ThenByDescending(x => x.Id)
            .Take(20)
            .ToList();

        var filterOptions = new
        {
            Services = await db.Services.AsNoTracking().OrderBy(s => s.Name).Select(s => s.Name).ToListAsync(ct),
            Models = await db.UsageLogs.AsNoTracking().Select(l => l.Model).Distinct().OrderBy(m => m).ToListAsync(ct),
            Groups = groupList,
        };

        return Results.Json(new
        {
            Hours = h,
            Summary = new
            {
                Requests = rows.Count,
                BalanceRequests = balanceCount,
                SubscriptionRequests = subCount,
                TotalTokens = totalTokens,
                BalanceRevenue = balanceRevenue,
                SubscriptionUsageValue = subUsageValue,
                SubscriptionPurchaseRevenue = subscriptionPurchaseRevenue,
                BilledValue = billedValue,
                CashRevenue = cashRevenue,
                BalanceUpstreamCost = balanceUpstreamCost,
                SubscriptionUpstreamCost = subUpstreamCost,
                TotalUpstreamCost = totalUpstream,
                BalanceProfit = balanceProfit,
                BalanceMarginPct = MarginPct(balanceProfit, balanceRevenue),
                CashProfit = cashProfit,
                CashMarginPct = MarginPct(cashProfit, cashRevenue),
                PerCallProfit = perCallProfit,
                PerCallMarginPct = MarginPct(perCallProfit, billedValue),
                LossRequests = lossCount,
                LossAmount = lossAmount,
                EqualCostRequests = equalCostCount,
            },
            ByService = byService,
            ByModel = byModel,
            ByGroup = byGroup,
            ByUser = byUser,
            Timeline = timeline,
            RecentCalls = recentMarginCalls,
            FilterOptions = filterOptions,
        }, JsonOpts);
    }
}
