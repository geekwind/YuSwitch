using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using YuSwitch.Data;
using YuSwitch.Data.Entities;

namespace YuSwitch.Services;

/// <summary>
/// Manages subscription lifecycle (assign, extend, purchase from balance, window resets,
/// and preflight quota validation for subscription-backed groups).
/// </summary>
public sealed class SubscriptionService
{
    private readonly IDbContextFactory<AppDbContext> _dbf;
    public SubscriptionService(IDbContextFactory<AppDbContext> dbf) => _dbf = dbf;

    public static (long Daily, long Weekly, long Monthly, bool ResetD, bool ResetW, bool ResetM) EffectiveWindowUsages(
        UserSubscriptionEntity sub, DateTime utcNow)
    {
        var resetD = sub.DailyWindowStart is null || (utcNow - sub.DailyWindowStart.Value) >= TimeSpan.FromHours(24);
        var resetW = sub.WeeklyWindowStart is null || (utcNow - sub.WeeklyWindowStart.Value) >= TimeSpan.FromDays(7);
        var resetM = sub.MonthlyWindowStart is null || (utcNow - sub.MonthlyWindowStart.Value) >= TimeSpan.FromDays(30);
        return (
            resetD ? 0 : sub.DailyUsage,
            resetW ? 0 : sub.WeeklyUsage,
            resetM ? 0 : sub.MonthlyUsage,
            resetD, resetW, resetM);
    }

    public static (bool Allowed, string? Error, UserSubscriptionEntity? Sub) CheckPreflight(
        AppDbContext db, int userId, GroupEntity group, DateTime utcNow)
    {
        var sub = db.UserSubscriptions.AsNoTracking()
            .SingleOrDefault(x => x.UserId == userId && x.GroupId == group.Id);
        if (sub is null)
            return (false, "no active subscription for this group", null);
        if (sub.Status != "active")
            return (false, $"subscription is {sub.Status}", sub);
        if (sub.ExpiresAt <= utcNow)
            return (false, "subscription expired", sub);

        var (dUsed, wUsed, mUsed, _, _, _) = EffectiveWindowUsages(sub, utcNow);
        if (group.DailyLimitCny is { } dLim && dLim > 0 && dUsed >= dLim)
            return (false, "daily subscription quota exceeded", sub);
        if (group.WeeklyLimitCny is { } wLim && wLim > 0 && wUsed >= wLim)
            return (false, "weekly subscription quota exceeded", sub);
        if (group.MonthlyLimitCny is { } mLim && mLim > 0 && mUsed >= mLim)
            return (false, "monthly subscription quota exceeded", sub);

        return (true, null, sub);
    }

    public async Task<UserSubscriptionEntity> AssignOrExtendAsync(
        int userId, int groupId, int validityDays, string? notes = null, int? planId = null, CancellationToken ct = default)
    {
        var days = Math.Clamp(validityDays <= 0 ? 30 : validityDays, 1, 36500);
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var group = await db.Groups.AsNoTracking().SingleOrDefaultAsync(g => g.Id == groupId, ct)
            ?? throw new ArgumentException("group not found");
        if (!group.IsSubscriptionType)
            throw new InvalidOperationException("group is not a subscription type");
        if (!await db.Users.AnyAsync(u => u.Id == userId, ct))
            throw new ArgumentException("user not found");

        var now = DateTime.UtcNow;
        var existing = await db.UserSubscriptions.SingleOrDefaultAsync(x => x.UserId == userId && x.GroupId == groupId, ct);
        if (existing is not null)
        {
            var baseExpiry = existing.Status == "active" && existing.ExpiresAt > now ? existing.ExpiresAt : now;
            if (existing.Status != "active" || existing.ExpiresAt <= now)
                existing.StartsAt = now;
            existing.ExpiresAt = baseExpiry.AddDays(days);
            existing.Status = "active";
            if (planId is not null) existing.PlanId = planId;
            if (!string.IsNullOrWhiteSpace(notes)) existing.Notes = notes.Trim();
            existing.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
            return existing;
        }

        var sub = new UserSubscriptionEntity
        {
            UserId = userId,
            GroupId = groupId,
            PlanId = planId,
            StartsAt = now,
            ExpiresAt = now.AddDays(days),
            Status = "active",
            Notes = notes?.Trim() ?? "",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.UserSubscriptions.Add(sub);
        await db.SaveChangesAsync(ct);
        return sub;
    }

    public async Task<(bool Ok, string Status, long NewBalance, UserSubscriptionEntity? Subscription)> PurchasePlanAsync(
        int userId, int planId, CancellationToken ct = default, Guid? operationId = null, string? planVersion = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var db = await _dbf.CreateDbContextAsync(ct);
                await using var tx = await db.Database.BeginTransactionAsync(ct);

                var plan = await db.SubscriptionPlans.AsNoTracking().SingleOrDefaultAsync(p => p.Id == planId, ct);
                if (operationId is { } op)
                {
                    var prior = await db.CreditLedger.AsNoTracking()
                        .SingleOrDefaultAsync(e => e.UserId == userId && e.OperationId == op, ct);
                    if (prior is not null)
                    {
                        if (prior.Kind != "subscription" || prior.Reference != $"plan-{planId}")
                            return (false, "operation_conflict", 0, null);
                        var balance = await db.Users.Where(u => u.Id == userId).Select(u => u.Balance).SingleAsync(ct);
                        var current = plan is null ? null : await db.UserSubscriptions.AsNoTracking()
                            .SingleOrDefaultAsync(s => s.UserId == userId && s.GroupId == plan.GroupId && s.PlanId == planId, ct);
                        return (true, "ok", balance, current);
                    }
                }
                if (plan is null || !plan.ForSale)
                    return (false, "plan_not_available", 0, null);
                if (planVersion is not null && planVersion != plan.UpdatedAt.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    return (false, "plan_changed", 0, null);
                var group = await db.Groups.AsNoTracking().SingleOrDefaultAsync(g => g.Id == plan.GroupId, ct);
                if (group is null || !group.Enabled || !group.IsSubscriptionType)
                    return (false, "group_not_available", 0, null);

                var price = Math.Max(0, plan.PriceCny);
                var now = DateTime.UtcNow;
                var nowStr = now.ToString("O");
                var affected = await db.Database.ExecuteSqlAsync(
                    $"UPDATE Users SET Balance = Balance - {price}, TotalSpent = TotalSpent + {price}, UpdatedAt = {nowStr} WHERE Id = {userId} AND Enabled = 1 AND Status = 'active' AND Balance >= {price}",
                    ct);
                if (affected != 1)
                {
                    await tx.RollbackAsync(ct);
                    return (false, "insufficient_balance", 0, null);
                }

                db.CreditLedger.Add(new CreditLedgerEntry
                {
                    UserId = userId,
                    OperationId = operationId,
                    AmountCents = -price,
                    Kind = "subscription",
                    Reference = $"plan-{plan.Id}",
                    Note = $"购买订阅：{plan.Name} ({plan.ValidityDays}天)",
                    CreatedAt = now,
                });

                var existing = await db.UserSubscriptions.SingleOrDefaultAsync(x => x.UserId == userId && x.GroupId == plan.GroupId, ct);
                UserSubscriptionEntity sub;
                if (existing is not null)
                {
                    var baseExp = existing.Status == "active" && existing.ExpiresAt > now ? existing.ExpiresAt : now;
                    if (existing.Status != "active" || existing.ExpiresAt <= now)
                        existing.StartsAt = now;
                    existing.ExpiresAt = baseExp.AddDays(Math.Max(1, plan.ValidityDays));
                    existing.Status = "active";
                    existing.PlanId = plan.Id;
                    existing.UpdatedAt = now;
                    sub = existing;
                }
                else
                {
                    sub = new UserSubscriptionEntity
                    {
                        UserId = userId,
                        GroupId = plan.GroupId,
                        PlanId = plan.Id,
                        StartsAt = now,
                        ExpiresAt = now.AddDays(Math.Max(1, plan.ValidityDays)),
                        Status = "active",
                        Notes = $"self-purchase: {plan.Name}",
                        CreatedAt = now,
                        UpdatedAt = now,
                    };
                    db.UserSubscriptions.Add(sub);
                }

                await db.SaveChangesAsync(ct);
                var bal = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Balance).SingleAsync(ct);
                await tx.CommitAsync(ct);
                return (true, "ok", bal, sub);
            }
            catch (SqliteException ex) when (attempt < 5 && (ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6))
            {
                await Task.Delay(15 * (attempt + 1), ct);
            }
        }
    }

    public async Task<UserSubscriptionEntity?> ResetUsageAsync(
        int subscriptionId, bool resetDaily, bool resetWeekly, bool resetMonthly, CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var sub = await db.UserSubscriptions.SingleOrDefaultAsync(x => x.Id == subscriptionId, ct);
        if (sub is null) return null;
        var now = DateTime.UtcNow;
        if (resetDaily) { sub.DailyUsage = 0; sub.DailyWindowStart = now; }
        if (resetWeekly) { sub.WeeklyUsage = 0; sub.WeeklyWindowStart = now; }
        if (resetMonthly) { sub.MonthlyUsage = 0; sub.MonthlyWindowStart = now; }
        sub.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return sub;
    }
}
