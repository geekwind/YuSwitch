using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using YuSwitch.Data;
using YuSwitch.Data.Entities;
using YuSwitch.Models;
using YuSwitch.Services;

namespace YuSwitch.Tests;

public sealed class ConcurrencyRegressionTests
{
    private const long Unit = (long)BillingPrecision.Scale;

    [Theory]
    [InlineData("total")]
    [InlineData("5h")]
    [InlineData("1d")]
    [InlineData("7d")]
    [InlineData("daily")]
    [InlineData("weekly")]
    [InlineData("monthly")]
    public async Task ConcurrentSettlementsCannotExceedRemainingAllowance(string window)
    {
        await using var factory = new LoadDb();
        var subscription = window is "daily" or "weekly" or "monthly";
        var key = new ApiKeyEntity
        {
            Id = 1, Name = "k", KeyValue = "sk-test", GroupId = 1, UserId = 1,
            QuotaLimit = (window == "total" ? 3 : 100) * Unit,
            RateLimit5h = (window == "5h" ? 3 : 100) * Unit,
            RateLimit1d = (window == "1d" ? 3 : 100) * Unit,
            RateLimit7d = (window == "7d" ? 3 : 100) * Unit,
        };
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(new UserEntity { Id = 1, Email = "user@example.invalid", Balance = 100 * Unit });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "svc" });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "m", Currency = "CNY", InputPricePer1M = 1_000_000m });
            db.Groups.Add(new GroupEntity
            {
                Id = 1, Name = "g", SubscriptionType = subscription ? "subscription" : "standard",
                DailyLimitCny = window == "daily" ? 3 * Unit : null,
                WeeklyLimitCny = window == "weekly" ? 3 * Unit : null,
                MonthlyLimitCny = window == "monthly" ? 3 * Unit : null,
            });
            if (subscription) db.UserSubscriptions.Add(new UserSubscriptionEntity { UserId = 1, GroupId = 1 });
            db.ApiKeys.Add(key);
            await db.SaveChangesAsync();
        }
        var config = new ConfigService(factory);
        await config.ReloadAsync();
        var billing = new BillingService(factory, config: config);
        // Reserve all requests before settling any of them to force a preflight race.
        var requests = Enumerable.Range(1, 24).Select(i =>
            new BillingService.IdempotencyContext($"trace-{i}", $"op-{i}", true, "hash")).ToArray();
        foreach (var req in requests)
            Assert.Equal("proceed", (await billing.PrepareRequestAsync(key, req, default)).Kind);

        var results = await Task.WhenAll(requests.Select(req => Task.Run(() =>
            billing.ChargeAsync(key, "m", new Usage { PromptTokens = 1 }, config,
                req.BillingId, req.RequestHash, req.TraceRequestId, true, "ok", "application/json", 200,
                new UsageLogEntity { ApiKeyId = 1, UserId = 1, IdempotencyKey = req.BillingId }))));
        Assert.Equal(3, results.Count(r => r.Charged));
        Assert.Equal(21, results.Count(r => r.Status == (subscription ? "subscription_quota_exceeded" : "quota_exceeded")));

        await using var check = factory.CreateDbContext();
        var charged = await check.UsageLogs.Where(x => x.BillingStatus == "charged").ToListAsync();
        Assert.Equal(3, charged.Count);
        Assert.Equal(3 * Unit, await check.UsageLogs.SumAsync(x => x.Cost));
        Assert.Equal(21, await check.UsageLogs.CountAsync(x => !x.Success && x.StatusCode == "402" && x.Cost == 0));
        Assert.Equal(0, await check.IdempotencyRecords.CountAsync(x => x.Status == "pending"));
        var saved = await check.ApiKeys.SingleAsync();
        Assert.All(new[] { saved.QuotaUsed, saved.Usage5h, saved.Usage1d, saved.Usage7d }, x => Assert.Equal(3 * Unit, x));
        Assert.Equal((subscription ? 100 : 97) * Unit, (await check.Users.SingleAsync()).Balance);
        Assert.Equal(subscription ? 0 : 3, await check.CreditLedger.CountAsync());
        if (subscription)
        {
            var sub = await check.UserSubscriptions.SingleAsync();
            Assert.All(new[] { sub.DailyUsage, sub.WeeklyUsage, sub.MonthlyUsage }, x => Assert.Equal(3 * Unit, x));
        }

        var paid = requests.Single(r => r.BillingId == charged.First().IdempotencyKey);
        Assert.Equal("replay", (await billing.PrepareRequestAsync(key, paid, default)).Kind);
        Assert.Equal("conflict", (await billing.PrepareRequestAsync(key, paid with { RequestHash = "changed" }, default)).Kind);
        Assert.Equal("denied", (await billing.PrepareRequestAsync(key, paid with { BillingId = "new" }, default)).Kind);
    }

    [Fact]
    public async Task ReclaimsOnlyAbandonedLocalReservationsWithMatchingPayload()
    {
        await using var factory = new LoadDb();
        var key = new ApiKeyEntity { Id = 1, UserId = 1 };
        var billing = new BillingService(factory);
        await using (var db = factory.CreateDbContext()) await db.Database.EnsureCreatedAsync();
        foreach (var id in new[] { "old", "remote", "local", "active" })
            Assert.Equal("proceed", (await billing.BeginRequestAsync(key, id, true, "body", "trace", default)).Kind);
        await using (var db = factory.CreateDbContext())
        {
            foreach (var r in db.IdempotencyRecords)
            {
                r.UpdatedAt = DateTime.UtcNow.AddDays(-3);
                if (r.IdempotencyKey == "old") r.PendingOwner = null;
                if (r.IdempotencyKey == "remote") r.PendingOwner = $"other-host|1234|{Guid.NewGuid():N}";
                if (r.IdempotencyKey == "local") r.PendingOwner = $"{Environment.MachineName}|{Environment.ProcessId}|{Guid.NewGuid():N}";
            }
            await db.SaveChangesAsync();
        }
        foreach (var id in new[] { "old", "remote", "active" })
            Assert.Equal("conflict", (await billing.BeginRequestAsync(key, id, true, "body", "trace", default)).Kind);
        Assert.Equal("conflict", (await billing.BeginRequestAsync(key, "local", true, "other", "trace", default)).Kind);
        var retries = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() =>
            billing.BeginRequestAsync(key, "local", true, "body", "trace", default))));
        Assert.Single(retries, x => x.Kind == "proceed");
        Assert.Equal(19, retries.Count(x => x.Kind == "conflict"));
    }

    [Fact]
    public async Task DisconnectedCircuitDropsSubscriptionsAndReloadsOnlyLiveViews()
    {
        var hub = new RealtimeNotificationService();
        var circuit = new RealtimeCircuit(hub);
        await circuit.OnConnectionUpAsync(null!, default);
        var updates = new List<NotificationContext?>();
        circuit.Subscribe("logs", "new-log", updates.Add);
        circuit.Subscribe("home", "new-log", _ => throw new Exception("disposed callback"));
        Assert.Equal(2, hub.SubscriberCount("new-log"));
        await circuit.OnConnectionDownAsync(null!, default);
        Assert.Equal(0, hub.SubscriberCount("new-log"));
        hub.BroadcastImmediate("new-log");
        Assert.Empty(updates);
        circuit.Unsubscribe("home", "new-log");
        await circuit.OnConnectionUpAsync(null!, default);
        Assert.True(Assert.Single(updates)!.RequiresReload);
        Assert.Equal(1, hub.SubscriberCount("new-log"));
        hub.BroadcastImmediate("new-log", new NotificationContext());
        Assert.Equal(2, updates.Count);
        circuit.Unsubscribe("logs", "new-log");
        Assert.Equal(0, hub.SubscriberCount("new-log"));
    }

    [Fact]
    public async Task NotificationsFlushDuringContinuousTrafficAndBoundOversizedBatches()
    {
        var events = new RealtimeNotificationService();
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        events.Subscribe("test", "signal", _ => first.TrySetResult(true));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!first.Task.IsCompleted)
        {
            events.Broadcast("signal", new NotificationContext(), 200);
            await Task.Delay(15, stop.Token);
        }

        var next = new TaskCompletionSource<NotificationContext?>(TaskCreationOptions.RunContinuationsAsynchronously);
        events.Subscribe("test", "new-log", c => next.TrySetResult(c));
        var row = new NewLogItem(DateTime.Now, "", "", "", "", "", true, "200",
            0, 0, 0, 0, 0, 0, false, 0, 0, false, "", "", "");
        events.Broadcast("new-log", new() { NewLogs = Enumerable.Repeat(row, 501).ToList() }, 10);
        var batch = await next.Task.WaitAsync(stop.Token);
        Assert.True(batch!.RequiresReload);
        Assert.Null(batch.NewLogs);
        events.Unsubscribe("test", "new-log");
        events.Unsubscribe("test", "signal");
        Assert.Equal(0, events.SubscriberCount("signal"));
    }

    [Fact]
    public async Task DiagnosticBurstDrainsFullyAndPreservesDistinctAttempts()
    {
        await using var factory = new LoadDb();
        await using (var db = factory.CreateDbContext()) await db.Database.EnsureCreatedAsync();
        using (var usage = new UsageService(factory, NullLogger<UsageService>.Instance, new AppSettingsService(factory)))
        {
            for (int i = 0; i < 1200; ++i)
                await usage.RecordAsync(new UsageLogEntity { Success = false, ApiKeyId = 1, IdempotencyKey = "same", RequestId = i.ToString() });
        }
        await using var check = factory.CreateDbContext();
        Assert.Equal(1200, await check.UsageLogs.Select(x => x.RequestId).Distinct().CountAsync());
    }

    [Fact]
    public async Task BatchSavepointsIsolateErrorsAndDoNotAcknowledgeBeforeCommit()
    {
        await using var factory = new LoadDb();
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(new UserEntity { Id = 1, Email = "writer@example.invalid", Balance = 100 });
            await db.SaveChangesAsync();
        }
        var writer = new BillingWriter(factory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = writer.ExecuteAsync(async db =>
        {
            ready.SetResult();
            await release.Task.WaitAsync(timeout.Token);
            return (true, 1);
        }, default);
        await ready.Task.WaitAsync(timeout.Token);
        var success = writer.ExecuteAsync(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE Users SET Balance = Balance - 4");
            return (true, 4);
        }, default);
        var rejected = writer.ExecuteAsync(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE Users SET Balance = Balance - 40");
            return (false, 0);
        }, default);
        var broken = writer.ExecuteAsync<int>(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE Users SET Balance = Balance - 20");
            await db.Database.ExecuteSqlRawAsync("INSERT INTO MissingTable VALUES (1)");
            return (true, 20);
        }, default);
        using var cancel = new CancellationTokenSource();
        var cancelled = writer.ExecuteAsync(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE Users SET Balance = Balance - 30");
            return (true, 30);
        }, cancel.Token);
        cancel.Cancel();
        var tail = writer.ExecuteAsync(async db =>
        {
            Assert.False(success.IsCompleted);
            Assert.Equal(96, (await db.Users.SingleAsync()).Balance);
            await db.Database.ExecuteSqlRawAsync("UPDATE Users SET Balance = Balance - 5");
            return (true, 5);
        }, default);
        release.SetResult();
        await first;
        Assert.Equal(4, await success);
        Assert.Equal(0, await rejected);
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => broken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(5, await tail);

        await using var check = factory.CreateDbContext();
        Assert.Equal(91, (await check.Users.SingleAsync()).Balance);
    }

    private sealed class LoadDb : IDbContextFactory<AppDbContext>, IAsyncDisposable
    {
        private readonly string _file = Path.Combine(Path.GetTempPath(), $"gateway-{Guid.NewGuid():N}.db");
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_file};Pooling=False").Options);

        public ValueTask DisposeAsync()
        {
            File.Delete(_file);
            return ValueTask.CompletedTask;
        }
    }
}
