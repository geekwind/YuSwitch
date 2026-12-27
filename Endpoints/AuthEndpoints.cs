using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using YuSwitch.Data;
using YuSwitch.Data.Entities;
using YuSwitch.Services;

namespace YuSwitch.Endpoints;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/client/auth");
        g.MapPost("/register", Register);
        g.MapPost("/quick-register", QuickRegister);
        g.MapPost("/login", Login);
        g.MapPost("/logout", Logout);
        g.MapGet("/me", Me);
        g.MapPost("/bind-contact", BindContact);
        g.MapPost("/reset-password", ResetPassword);
        g.MapGet("/credits", Credits);
        g.MapGet("/api-keys", ListKeys);
        g.MapPost("/api-keys", CreateKey);
        g.MapPut("/api-keys/{id:int}", UpdateKey);
        g.MapDelete("/api-keys/{id:int}", DeleteKey);
        app.MapGet("/client/account", Me);
        app.MapGet("/client/usage-logs", UsageLogs);
        app.MapGet("/client/models", Models);
        app.MapGet("/client/subscriptions", Subscriptions);
        app.MapPost("/client/subscriptions/purchase", PurchaseSubscription);
        app.MapPortal();
        return app;
    }

    private static async Task<IResult> Register(RegisterBody body, UserService users, CancellationToken ct)
    {
        try { var u = await users.RegisterAsync(body.Email, body.Password, ct); return Results.Created("/client/auth/me", new { id = u.Id, email = u.Email, username = u.Username }); }
        catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message }); }
    }

    private static async Task<IResult> QuickRegister(
        QuickRegisterBody body, UserService users, IDbContextFactory<AppDbContext> dbf, ConfigService config, HttpContext ctx, CancellationToken ct)
    {
        try
        {
            var (u, token, plainPassword) = await users.QuickRegisterAsync(
                body.MachineUid, body.Password, ctx.Connection.RemoteIpAddress?.ToString(), ct);
            var rawKey = "sk-user-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            await using var db = await dbf.CreateDbContextAsync(ct);
            var keyEntity = new ApiKeyEntity
            {
                Name = "智禹Agent默认Key",
                KeyValue = rawKey,
                UserId = u.Id,
                AllowedModels = "*",
                Enabled = true,
            };
            db.ApiKeys.Add(keyEntity);
            await db.SaveChangesAsync(ct);
            await config.ReloadAsync(ct);

            ctx.Response.Cookies.Append("ys_session", token, new CookieOptions
            {
                HttpOnly = true,
                Secure = ctx.Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = "/",
                Expires = DateTimeOffset.UtcNow.AddDays(30),
            });
            return Results.Created("/client/auth/me", new
            {
                user = new { id = u.Id, email = u.Email, username = u.Username, phone = u.Phone, isGuest = u.IsGuest },
                sessionToken = token,
                expiresIn = 2592000,
                generatedPassword = string.IsNullOrEmpty(body.Password) ? plainPassword : null,
                apiKey = new { id = keyEntity.Id, name = keyEntity.Name, keyValue = rawKey },
            });
        }
        catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message, code = e.Message }); }
    }

    private static async Task<IResult> Login(LoginBody body, UserService users, HttpContext ctx, CancellationToken ct)
    {
        var account = string.IsNullOrWhiteSpace(body.Account) ? (body.Email ?? "") : body.Account;
        var result = await users.LoginAsync(account, body.Password, ctx.Connection.RemoteIpAddress?.ToString(), ct);
        if (result is null) return Results.Unauthorized();
        PortalEndpoints.SetSession(ctx, result.Value.Token);
        return Results.Ok(new
        {
            user = new
            {
                id = result.Value.User.Id,
                email = result.Value.User.Email,
                username = result.Value.User.Username,
                phone = result.Value.User.Phone,
                isGuest = result.Value.User.IsGuest,
            },
            sessionToken = result.Value.Token,
            expiresIn = 2592000,
        });
    }

    private static async Task<IResult> Logout(UserService users, HttpContext ctx, CancellationToken ct)
    {
        if (ctx.Request.Headers.ContainsKey("X-Portal-User") && await Current(users, ctx, ct) is null)
            return Results.Unauthorized();
        var tok = ctx.Request.Cookies["ys_session"] ?? ExtractBearerToken(ctx);
        await users.RevokeAsync(tok, ct);
        ctx.Response.Cookies.Delete("ys_session", new CookieOptions { Path = "/" });
        return Results.NoContent();
    }

    private static async Task<IResult> Me(UserService users, AppSettingsService settings, HttpContext ctx, CancellationToken ct)
    {
        var u = await Current(users, ctx, ct);
        if (u is null) return Results.Unauthorized();
        var fx = settings.UsdToCnyRate;
        return Results.Ok(new
        {
            id = u.Id,
            appName = settings.AppName,
            email = u.Email,
            username = u.Username,
            phone = u.Phone,
            isGuest = u.IsGuest,
            hasMachineUid = !string.IsNullOrEmpty(u.MachineUid),
            balance = u.Balance,
            balanceCny = BillingPrecision.ToCny(u.Balance),
            balanceUsd = BillingPrecision.ToUsd(u.Balance, fx),
            totalSpent = u.TotalSpent,
            totalSpentCny = BillingPrecision.ToCny(u.TotalSpent),
            usdToCnyRate = fx,
            currency = "CNY",
            status = u.Status,
            emailVerified = u.EmailVerified,
        });
    }

    private static async Task<IResult> BindContact(
        BindContactBody body, UserService users, AppSettingsService settings, HttpContext ctx, CancellationToken ct)
    {
        var u = await Current(users, ctx, ct);
        if (u is null) return Results.Unauthorized();
        try
        {
            var updated = await users.BindContactAsync(u.Id, body.Email, body.Phone, body.Username, ct);
            var fx = settings.UsdToCnyRate;
            return Results.Ok(new
            {
                id = updated.Id,
                email = updated.Email,
                username = updated.Username,
                phone = updated.Phone,
                isGuest = updated.IsGuest,
                hasMachineUid = !string.IsNullOrEmpty(updated.MachineUid),
                balance = updated.Balance,
                balanceCny = BillingPrecision.ToCny(updated.Balance),
                balanceUsd = BillingPrecision.ToUsd(updated.Balance, fx),
                totalSpent = updated.TotalSpent,
                totalSpentCny = BillingPrecision.ToCny(updated.TotalSpent),
                usdToCnyRate = fx,
                currency = "CNY",
                status = updated.Status,
                emailVerified = updated.EmailVerified,
            });
        }
        catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        catch (InvalidOperationException e) { return Results.Conflict(new { error = e.Message }); }
    }

    private static async Task<IResult> ResetPassword(
        ResetPasswordBody body, UserService users, HttpContext ctx, CancellationToken ct)
    {
        var u = await Current(users, ctx, ct);
        if (u is null) return Results.Unauthorized();
        try
        {
            await users.ResetPasswordAsync(u.Id, body.CurrentPassword, body.NewPassword, ct);
            return Results.Ok(new { ok = true });
        }
        catch (UnauthorizedAccessException e) { return Results.BadRequest(new { error = e.Message }); }
        catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
    }

    private static async Task<IResult> Credits(UserService users, IDbContextFactory<AppDbContext> dbf, AppSettingsService settings, HttpContext ctx, CancellationToken ct, int limit = 100, int offset = 0)
    {
        var u = await Current(users, ctx, ct);
        if (u is null) return Results.Unauthorized();
        await using var db = await dbf.CreateDbContextAsync(ct);
        var ledger = db.CreditLedger.AsNoTracking().Where(x => x.UserId == u.Id);
        var total = await ledger.CountAsync(ct);
        var rows = await ledger.OrderByDescending(x => x.Id)
            .Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 100)).ToListAsync(ct);
        var fx = settings.UsdToCnyRate;
        return Results.Ok(new
        {
            balance = u.Balance,
            balanceCny = BillingPrecision.ToCny(u.Balance),
            balanceUsd = BillingPrecision.ToUsd(u.Balance, fx),
            totalSpentCny = BillingPrecision.ToCny(u.TotalSpent),
            usdToCnyRate = fx,
            total,
            entries = rows.Select(x => new
            {
                x.Id,
                x.UserId,
                x.AmountCents,
                amountCny = BillingPrecision.ToCny(x.AmountCents),
                x.Kind,
                x.Reference,
                x.Note,
                CreatedAt = DateTime.SpecifyKind(x.CreatedAt, DateTimeKind.Utc),
            }),
        });
    }

    private static async Task<IResult> ListKeys(UserService users, IDbContextFactory<AppDbContext> dbf, ApiKeyLimiter limiter, HttpContext ctx, CancellationToken ct)
    {
        var u = await Current(users, ctx, ct);
        if (u is null) return Results.Unauthorized();
        await using var db = await dbf.CreateDbContextAsync(ct);
        var keyRows = await db.ApiKeys.AsNoTracking()
            .Where(x => x.UserId == u.Id)
            .OrderByDescending(x => x.Id)
            .Select(x => new
            {
                x.Id,
                x.Name,
                x.KeyValue,
                x.Enabled,
                x.AllowedModels,
                x.GroupId,
                GroupName = x.Group != null ? x.Group.Name : null,
                x.QuotaLimit,
                x.QuotaUsed,
                x.MaxConcurrency,
                x.CreatedAt,
            })
            .ToListAsync(ct);
        var keys = keyRows.Select(x => new
        {
            x.Id,
            x.Name,
            x.KeyValue,
            x.Enabled,
            x.AllowedModels,
            x.GroupId,
            x.GroupName,
            x.QuotaLimit,
            x.QuotaUsed,
            quotaLimitCny = BillingPrecision.ToCny(x.QuotaLimit),
            quotaUsedCny = BillingPrecision.ToCny(x.QuotaUsed),
            x.MaxConcurrency,
            inFlight = limiter.GetInFlight(x.Id),
            CreatedAt = DateTime.SpecifyKind(x.CreatedAt, DateTimeKind.Local),
        });
        return Results.Ok(new { items = keys });
    }

    private static async Task<IResult> CreateKey(UserService users, IDbContextFactory<AppDbContext> dbf, ConfigService config, HttpContext ctx, CancellationToken ct)
    {
        var u = await Current(users, ctx, ct);
        if (u is null) return Results.Unauthorized();
        CreateKeyBody? body = null;
        if (ctx.Request.ContentLength != 0)
        {
            try { body = await ctx.Request.ReadFromJsonAsync<CreateKeyBody>(ct); } catch { }
        }
        await using var db = await dbf.CreateDbContextAsync(ct);
        int? groupId = null;
        if (body?.GroupId is int reqGid)
        {
            var grp = await db.Groups.AsNoTracking().SingleOrDefaultAsync(g => g.Id == reqGid && g.Enabled, ct);
            if (grp is null || grp.IsExclusive) return Results.BadRequest(new { error = "invalid or exclusive group" });
            groupId = grp.Id;
        }
        var raw = "sk-user-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var k = new ApiKeyEntity
        {
            Name = string.IsNullOrWhiteSpace(body?.Name) ? u.Email : body!.Name!.Trim(),
            KeyValue = raw,
            UserId = u.Id,
            GroupId = groupId,
            AllowedModels = string.IsNullOrWhiteSpace(body?.AllowedModels) ? "*" : body!.AllowedModels!.Trim(),
            Enabled = true,
        };
        db.ApiKeys.Add(k);
        await db.SaveChangesAsync(ct);
        await config.ReloadAsync(ct);
        return Results.Ok(new { id = k.Id, name = k.Name, key = raw, keyValue = raw, groupId = k.GroupId, allowedModels = k.AllowedModels, enabled = k.Enabled });
    }

    private static async Task<IResult> UpdateKey(int id, UpdateKeyBody body, UserService users, IDbContextFactory<AppDbContext> dbf, ConfigService config, HttpContext ctx, CancellationToken ct)
    {
        var u = await Current(users, ctx, ct);
        if (u is null) return Results.Unauthorized();
        await using var db = await dbf.CreateDbContextAsync(ct);
        var k = await db.ApiKeys.SingleOrDefaultAsync(x => x.Id == id && x.UserId == u.Id, ct);
        if (k is null) return Results.NotFound();
        if (body.Name is not null) k.Name = body.Name.Trim();
        if (body.AllowedModels is not null) k.AllowedModels = string.IsNullOrWhiteSpace(body.AllowedModels) ? "*" : body.AllowedModels.Trim();
        if (body.Enabled is bool en) k.Enabled = en;
        await db.SaveChangesAsync(ct);
        await config.ReloadAsync(ct);
        return Results.Ok(new { id = k.Id, name = k.Name, keyValue = k.KeyValue, enabled = k.Enabled, allowedModels = k.AllowedModels });
    }

    private static async Task<IResult> DeleteKey(int id, UserService users, IDbContextFactory<AppDbContext> dbf, ConfigService config, HttpContext ctx, CancellationToken ct)
    {
        var u = await Current(users, ctx, ct);
        if (u is null) return Results.Unauthorized();
        await using var db = await dbf.CreateDbContextAsync(ct);
        var k = await db.ApiKeys.SingleOrDefaultAsync(x => x.Id == id && x.UserId == u.Id, ct);
        if (k is null) return Results.NotFound();
        db.ApiKeys.Remove(k);
        await db.SaveChangesAsync(ct);
        await config.ReloadAsync(ct);
        return Results.NoContent();
    }

    private static string? ExtractBearerToken(HttpContext ctx)
    {
        var auth = ctx.Request.Headers.Authorization.ToString();
        return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth["Bearer ".Length..].Trim() : null;
    }

    private static async Task<UserEntity?> Current(UserService users, HttpContext ctx, CancellationToken ct)
    {
        var user = await users.ResolveAsync(ctx.Request.Cookies["ys_session"] ?? ExtractBearerToken(ctx), ct);
        // The optional UI binding can reject a stale tab, never select or authenticate a user.
        if (ctx.Request.Headers.TryGetValue("X-Portal-User", out var id) &&
            (!int.TryParse(id, out var expected) || user?.Id != expected))
            return null;
        return user;
    }
    private sealed record RegisterBody(string Email, string Password);
    private sealed record QuickRegisterBody(string MachineUid, string? Password = null);
    private sealed record LoginBody(string? Email, string Password, string? Account = null);
    private sealed record BindContactBody(string? Email = null, string? Phone = null, string? Username = null);
    private sealed record ResetPasswordBody(string NewPassword, string? CurrentPassword = null);
    private sealed record CreateKeyBody(string? Name, string? AllowedModels, int? GroupId = null);
    private sealed record UpdateKeyBody(string? Name, string? AllowedModels, bool? Enabled);
    private sealed record PurchasePlanBody(int PlanId, Guid? OperationId = null, string? PlanVersion = null);

    private static async Task<IResult> UsageLogs(UserService users, IDbContextFactory<AppDbContext> dbf, HttpContext ctx, int limit = 50, int offset = 0, CancellationToken ct = default)
    {
        var u = await Current(users, ctx, ct);
        if (u is null) return Results.Unauthorized();
        limit = Math.Clamp(limit, 1, 100);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var q = db.UsageLogs.AsNoTracking().Where(x => x.UserId == u.Id);
        var total = await q.CountAsync(ct);
        var rawRows = await q.OrderByDescending(x => x.Timestamp).ThenByDescending(x => x.Id).Skip(Math.Max(0, offset)).Take(limit).Select(x => new
        {
            x.Id,
            x.Timestamp,
            x.Model,
            x.PromptTokens,
            x.CompletionTokens,
            x.TotalTokens,
            x.ReasoningTokens,
            x.CacheCreationTokens,
            x.CacheReadTokens,
            x.CacheHit,
            x.Cost,
            x.BaseCost,
            x.RateMultiplier,
            x.BillingType,
            x.GroupName,
            x.LongContextApplied,
            x.Success,
            x.StatusCode,
            x.BillingStatus,
        }).ToListAsync(ct);
        var rows = rawRows.Select(x => new
        {
            x.Id,
            Timestamp = DateTime.SpecifyKind(x.Timestamp, DateTimeKind.Local),
            x.Model,
            x.PromptTokens,
            x.CompletionTokens,
            x.TotalTokens,
            x.ReasoningTokens,
            x.CacheCreationTokens,
            x.CacheReadTokens,
            x.CacheHit,
            x.Cost,
            costCny = BillingPrecision.ToCny(x.Cost),
            baseCostCny = BillingPrecision.ToCny(x.BaseCost),
            x.RateMultiplier,
            x.BillingType,
            x.GroupName,
            x.LongContextApplied,
            x.Success,
            x.StatusCode,
            x.BillingStatus,
        });
        return Results.Ok(new { total, items = rows });
    }

    private static Task<IResult> Models(ConfigService config, AppSettingsService settings)
    {
        var fx = settings.UsdToCnyRate;
        var items = config.Snapshot.Models
            .Where(x => x.Enabled)
            .GroupBy(x => x.ModelName, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var x = g.First();
                var p = PricingCatalogService.Resolve(x.ModelName, x, config.Snapshot.CatalogPrices);
                var curr = p?.Currency ?? x.Currency;
                var inP = p?.InputPricePer1M ?? x.InputPricePer1M;
                var outP = p?.OutputPricePer1M ?? x.OutputPricePer1M;
                var crP = p?.CacheReadPricePer1M ?? x.CacheReadPricePer1M;
                var ccP = p?.CacheCreationPricePer1M ?? x.CacheCreationPricePer1M;
                var rP = p?.ReasoningPricePer1M ?? x.ReasoningPricePer1M;
                return new
                {
                    id = x.ModelName,
                    source = p?.Source ?? "service",
                    inputPricePer1M = inP,
                    outputPricePer1M = outP,
                    cacheReadPricePer1M = crP,
                    cacheCreationPricePer1M = ccP,
                    reasoningPricePer1M = rP,
                    currency = curr,
                    inputCnyPer1M = BillingPrecision.ConvertCurrencyAmount(inP, curr, fx),
                    outputCnyPer1M = BillingPrecision.ConvertCurrencyAmount(outP, curr, fx),
                    cacheReadCnyPer1M = BillingPrecision.ConvertCurrencyAmount(crP, curr, fx),
                    cacheCreationCnyPer1M = BillingPrecision.ConvertCurrencyAmount(ccP, curr, fx),
                    reasoningCnyPer1M = BillingPrecision.ConvertCurrencyAmount(rP, curr, fx),
                    longContextThreshold = p?.LongContextThreshold ?? 0,
                    pricePerImage = p?.PricePerImage ?? 0m,
                    pricePer1MChars = p?.PricePer1MChars ?? 0m,
                    pricePerAudioMinute = p?.PricePerAudioMinute ?? 0m,
                    vision = x.SupportsVision,
                    tools = x.SupportsTools,
                    reasoning = x.SupportsReasoning,
                    embeddings = x.SupportsEmbeddings,
                    rerank = x.SupportsRerank,
                    imageGen = x.SupportsImageGen,
                    audio = x.SupportsAudio,
                };
            });
        return Task.FromResult(Results.Ok(new { usdToCnyRate = fx, data = items }));
    }

    private static async Task<IResult> Subscriptions(
        UserService users, IDbContextFactory<AppDbContext> dbf, AppSettingsService settings, HttpContext ctx, CancellationToken ct)
    {
        var u = await Current(users, ctx, ct);
        if (u is null) return Results.Unauthorized();
        await using var db = await dbf.CreateDbContextAsync(ct);
        var fx = settings.UsdToCnyRate;
        var groups = await db.Groups.AsNoTracking().ToDictionaryAsync(g => g.Id, ct);
        var now = DateTime.UtcNow;

        var activeSubs = await db.UserSubscriptions.AsNoTracking()
            .Where(s => s.UserId == u.Id)
            .OrderByDescending(s => s.ExpiresAt)
            .ToListAsync(ct);

        var plans = await db.SubscriptionPlans.AsNoTracking()
            .Where(p => p.ForSale)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Id)
            .ToListAsync(ct);

        return Results.Ok(new
        {
            usdToCnyRate = fx,
            subscriptions = activeSubs.Select(s =>
            {
                groups.TryGetValue(s.GroupId, out var g);
                var (dUsed, wUsed, mUsed, _, _, _) = SubscriptionService.EffectiveWindowUsages(s, now);
                return new
                {
                    s.Id,
                    s.GroupId,
                    GroupName = g?.Name ?? "",
                    StartsAt = DateTime.SpecifyKind(s.StartsAt, DateTimeKind.Utc),
                    ExpiresAt = DateTime.SpecifyKind(s.ExpiresAt, DateTimeKind.Utc),
                    EffectiveStatus = s.Status == "active" && s.ExpiresAt <= now ? "expired" : s.Status,
                    DailyUsageCny = BillingPrecision.ToCny(dUsed),
                    WeeklyUsageCny = BillingPrecision.ToCny(wUsed),
                    MonthlyUsageCny = BillingPrecision.ToCny(mUsed),
                    DailyLimitCny = g?.DailyLimitCny is { } d ? BillingPrecision.ToCny(d) : (decimal?)null,
                    WeeklyLimitCny = g?.WeeklyLimitCny is { } w ? BillingPrecision.ToCny(w) : (decimal?)null,
                    MonthlyLimitCny = g?.MonthlyLimitCny is { } m ? BillingPrecision.ToCny(m) : (decimal?)null,
                };
            }),
            plans = plans.Select(p =>
            {
                groups.TryGetValue(p.GroupId, out var g);
                return new
                {
                    p.Id,
                    p.GroupId,
                    GroupName = g?.Name ?? "",
                    p.Name,
                    p.Description,
                    // The web client reuses this token until a successful purchase refreshes the offer.
                    PurchaseId = Guid.NewGuid(),
                    PlanVersion = p.UpdatedAt.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    PriceCny = BillingPrecision.ToCny(p.PriceCny),
                    PriceUsd = BillingPrecision.ToUsd(p.PriceCny, fx),
                    p.ValidityDays,
                    RateMultiplier = g?.RateMultiplier ?? 1.0m,
                    DailyLimitCny = g?.DailyLimitCny is { } d ? BillingPrecision.ToCny(d) : (decimal?)null,
                    WeeklyLimitCny = g?.WeeklyLimitCny is { } w ? BillingPrecision.ToCny(w) : (decimal?)null,
                    MonthlyLimitCny = g?.MonthlyLimitCny is { } m ? BillingPrecision.ToCny(m) : (decimal?)null,
                };
            }),
            availableGroups = groups.Values.Where(g => g.Enabled && !g.IsExclusive)
                .Select(g => new { g.Id, g.Name, g.SubscriptionType, g.RateMultiplier }),
        });
    }

    private static async Task<IResult> PurchaseSubscription(
        PurchasePlanBody body, UserService users, SubscriptionService subs, AppSettingsService settings, HttpContext ctx, CancellationToken ct)
    {
        var u = await Current(users, ctx, ct);
        if (u is null) return Results.Unauthorized();
        var (ok, status, bal, sub) = await subs.PurchasePlanAsync(u.Id, body.PlanId, ct, body.OperationId, body.PlanVersion);
        if (!ok)
        {
            return status switch
            {
                "plan_changed" => Results.Conflict(new { error = "套餐信息已更新，请刷新后再确认购买" }),
                "operation_conflict" => Results.Conflict(new { error = "购买请求与历史记录不一致，请刷新后核对流水" }),
                "insufficient_balance" => Results.BadRequest(new { error = "账户余额不足，请先充值" }),
                "plan_not_available" or "group_not_available" => Results.BadRequest(new { error = "该套餐暂不可用" }),
                _ => Results.BadRequest(new { error = status }),
            };
        }
        return Results.Ok(new
        {
            ok = true,
            balanceCny = BillingPrecision.ToCny(bal),
            balanceUsd = BillingPrecision.ToUsd(bal, settings.UsdToCnyRate),
            subscription = sub,
        });
    }
}
