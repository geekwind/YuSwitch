using Microsoft.EntityFrameworkCore;
using YuSwitch.Data;
using YuSwitch.Data.Entities;
using YuSwitch.Models;

namespace YuSwitch.Services;

public sealed class BillingService
{
    private readonly IDbContextFactory<AppDbContext> _dbf;
    public BillingService(IDbContextFactory<AppDbContext> dbf) => _dbf = dbf;

    public async Task<(bool Allowed, string? Error)> PreflightAsync(ApiKeyEntity? key, CancellationToken ct)
    {
        if (key?.UserId is not int uid) return (true, null);
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var u = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == uid, ct);
        if (u is null || !u.Enabled || u.Status != "active") return (false, "account disabled");
        if (u.Balance <= 0) return (false, "insufficient balance");
        return (true, null);
    }

    public async Task<(bool Charged, long Cost, string Status)> ChargeAsync(ApiKeyEntity? key, string modelName, Usage? usage, ConfigService config, string requestId, bool success, CancellationToken ct)
    {
        if (key?.UserId is not int uid) return (true, 0, "admin");
        if (!success || usage is null || usage.TotalTokens <= 0) return (false, 0, "unbilled_no_usage");
        var model = config.Snapshot.Models.FirstOrDefault(x => x.Enabled && x.Matches(modelName));
        if (model is null) return (false, 0, "unbilled_unknown_price");
        var cost = (long)Math.Max(0, decimal.Round((usage.PromptTokens * model.InputPricePer1M + usage.CompletionTokens * model.OutputPricePer1M + usage.CacheReadInputTokens * model.CacheReadPricePer1M) / 1_000_000m, 0, MidpointRounding.AwayFromZero));
        await using var db = await _dbf.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.UsageLogs.AnyAsync(x => x.RequestId == requestId && x.RequestId != "", ct)) return (true, 0, "duplicate");
        var affected = await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE Users SET Balance = Balance - {cost}, TotalSpent = TotalSpent + {cost} WHERE Id = {uid} AND Enabled = 1 AND Status = 'active' AND Balance >= {cost}", ct);
        if (affected != 1) return (false, cost, "insufficient_balance");
        db.CreditLedger.Add(new CreditLedgerEntry { UserId = uid, AmountCents = -cost, Kind = "usage", Reference = requestId, Note = modelName });
        db.UsageLogs.Add(new UsageLogEntity { UserId = uid, ApiKeyId = key.Id, ApiKeyName = key.Name, Model = modelName, PromptTokens = usage.PromptTokens, CompletionTokens = usage.CompletionTokens, TotalTokens = usage.TotalTokens, Cost = cost, RequestId = requestId, BillingStatus = "charged", Success = true, StatusCode = "200" });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (true, cost, "charged");
    }
}
