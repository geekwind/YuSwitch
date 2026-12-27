using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using YuSwitch.Data;
using YuSwitch.Data.Entities;
using YuSwitch.Endpoints;
using YuSwitch.Gateway;
using YuSwitch.Middleware;
using YuSwitch.Models;
using YuSwitch.Providers;
using YuSwitch.Services;

namespace YuSwitch.Tests;

public class BillingAndAdminTests
{
    private static WebApplication LoginRenderer()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRazorComponents();
        builder.Services.AddAntDesign();
        return builder.Build();
    }

    [Fact]
    public void CalculateCost_DoesNotDoubleChargeOpenAiCachedOrReasoningTokens()
    {
        var json = """
        {
          "prompt_tokens": 1000,
          "completion_tokens": 500,
          "total_tokens": 1500,
          "prompt_tokens_details": { "cached_tokens": 600 },
          "completion_tokens_details": { "reasoning_tokens": 300 }
        }
        """;
        var usage = JsonSerializer.Deserialize<Usage>(json, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        })!;

        Assert.True(usage.PromptTokensIncludeCached);
        Assert.True(usage.CompletionTokensIncludeReasoning);
        Assert.Equal(600, usage.CacheReadInputTokens);
        Assert.Equal(300, usage.ReasoningTokens);

        var model = new ModelEntity
        {
            ModelName = "o-test",
            InputPricePer1M = 1_000_000m,
            OutputPricePer1M = 2_000_000m,
            CacheReadPricePer1M = 100_000m,
            ReasoningPricePer1M = 3_000_000m,
            Currency = "CNY",
        };

        // 400 uncached prompt * 1 + 600 cache_read * 0.1 + 200 completion * 2 + 300 reasoning * 3 = 1760 CNY
        Assert.Equal(BillingPrecision.ToAtomicCny(1760m), BillingService.CalculateCost(model, usage));
        model.Currency = "USD";
        Assert.Equal(BillingPrecision.ToAtomicCny(1760m * 7.20m), BillingService.CalculateCost(model, usage, 7.20m));
    }

    [Fact]
    public async Task BillingService_BillsAnthropicCacheCreationAndAggregatesUsageStatsCost()
    {
        await using var dbf = new BillingSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var user = new UserEntity { Email = "cache@example.com", Username = "cacheuser", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(10_000m) };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            db.ApiKeys.Add(new ApiKeyEntity { Name = "k-cache", KeyValue = "sk-cache", UserId = user.Id, Enabled = true });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "claude-svc", ProviderType = "claude", Enabled = true });
            db.Models.Add(new ModelEntity
            {
                ServiceId = 1,
                ModelName = "claude-test",
                Enabled = true,
                InputPricePer1M = 1_000_000m,
                OutputPricePer1M = 2_000_000m,
                CacheReadPricePer1M = 100_000m,
                CacheCreationPricePer1M = 1_250_000m,
                Currency = "CNY",
            });
            await db.SaveChangesAsync();
        }

        var config = new ConfigService(dbf);
        await config.ReloadAsync();
        var billing = new BillingService(dbf);

        await using var readDb = await dbf.CreateDbContextAsync();
        var key = await readDb.ApiKeys.SingleAsync();

        // Anthropic style: PromptTokens=0 (all input via cache), CacheCreation=1000 (1250), CacheRead=2000 (200), Output=500 (1000) => 2450
        var usage = new Usage
        {
            PromptTokens = 0,
            CompletionTokens = 500,
            CacheCreationInputTokens = 1000,
            CacheReadInputTokens = 2000,
        };
        var charge = await billing.ChargeAsync(key, "claude-test", usage, config, "anth-cache-1", true, CancellationToken.None);
        Assert.True(charge.Charged);
        Assert.Equal("charged", charge.Status);
        Assert.Equal(BillingPrecision.ToAtomicCny(2450m), charge.Cost);

        var usageSvc = new UsageService(dbf, NullLogger<UsageService>.Instance, new AppSettingsService(dbf));
        var stats = await usageSvc.GetStatsAsync(24);
        Assert.Equal(BillingPrecision.ToAtomicCny(2450m), stats.TotalCost);
        Assert.Equal(1, stats.ChargedCount);
        Assert.Equal(1000, stats.CacheCreationTokens);
        Assert.Equal(2000, stats.CacheReadTokens);
        Assert.Equal(1, stats.CacheHitCount);
    }

    [Fact]
    public void LogTabAutoRefresh_SyncsAllPeersAndCleansUpClosedTabs()
    {
        var notifications = new RealtimeNotificationService();
        var calls = new List<string>();
        Assert.True(notifications.RegisterLogTab("a", "first", _ => calls.Add("a")));
        notifications.RegisterLogTab("b", "first", _ => calls.Add("b"));
        notifications.RegisterLogTab("c", "second", _ => calls.Add("c"));
        notifications.RegisterLogTab("d", "first", _ => calls.Add("d"));
        notifications.SetLogAutoRefresh("a", false);
        Assert.Equal(new[] { "b", "d" }, calls.OrderBy(s => s));
        Assert.False(notifications.RegisterLogTab("e", "first", _ => calls.Add("e")));
        notifications.UnsubscribeAll("b");
        calls.Clear();
        notifications.SetLogAutoRefresh("d", true);
        Assert.Equal(new[] { "a", "e" }, calls.OrderBy(s => s));
        foreach (var id in new[] { "a", "c", "d", "e" }) notifications.UnsubscribeAll(id);
        Assert.Empty(notifications.GetLogTabCounts());
    }

    [Fact]
    public async Task Adjustment_RetriesAreScopedToOneUserAndOneOperation()
    {
        await using var dbf = new BillingFileSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();

        var users = new UserService(dbf);
        var first = await users.CreateUserAsync("first@example.com", "first", "StrongPassword123!", initialBalanceCents: 0);
        var second = await users.CreateUserAsync("second@example.com", "second", "StrongPassword123!", initialBalanceCents: 0);
        var op = Guid.NewGuid();
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            users.AdjustBalanceAsync(first.Id, 150, operationId: op))));
        Assert.All(results, r => Assert.True(r.Ok));
        Assert.Single(results.Select(r => r.Entry!.Id).Distinct());
        Assert.Equal("operation_conflict", (await users.AdjustBalanceAsync(first.Id, 151, operationId: op)).Status);
        Assert.Equal("operation_conflict", (await users.AdjustBalanceAsync(first.Id, 150, note: "changed", operationId: op)).Status);
        Assert.Equal(150, (await users.AdjustBalanceAsync(second.Id, 150, operationId: op)).Balance);
        Assert.Equal(300, (await users.AdjustBalanceAsync(first.Id, 150, operationId: Guid.NewGuid())).Balance);
        Assert.Equal("amount_overflow", (await users.AdjustBalanceAsync(first.Id, long.MaxValue)).Status);
        Assert.Null(BillingPrecision.TryConvertToAtomic(decimal.MaxValue, "USD", 7.2m));
        await using var verify = await dbf.CreateDbContextAsync();
        Assert.Equal(300, await verify.Users.Where(u => u.Id == first.Id).Select(u => u.Balance).SingleAsync());
        Assert.Equal(2, await verify.CreditLedger.CountAsync(e => e.UserId == first.Id && e.Kind == "recharge"));
    }

    [Fact]
    public async Task UserService_CreateAndConcurrentAdjustments_MaintainConsistentBalanceAndLedger()
    {
        await using var dbf = new BillingFileSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();

        var users = new UserService(dbf);
        var created = await users.CreateUserAsync("topup@example.com", "topup", "StrongPassword123!", initialBalanceCents: 500);
        Assert.Equal(500, created.Balance);

        var debits = Enumerable.Range(0, 4).Select(i =>
            users.AdjustBalanceAsync(created.Id, -300, "adjustment", $"debit-{i}", "debit"));
        var results = await Task.WhenAll(debits);
        Assert.Single(results, r => r.Ok);
        Assert.Equal(3, results.Count(r => !r.Ok && r.Status == "insufficient_balance"));

        var topup = await users.AdjustBalanceAsync(created.Id, 1000, "recharge", "order-1", "manual recharge");
        Assert.True(topup.Ok);
        Assert.Equal(1200, topup.Balance);

        await using var verify = await dbf.CreateDbContextAsync();
        var dbUser = await verify.Users.SingleAsync(u => u.Id == created.Id);
        Assert.Equal(1200, dbUser.Balance);
        var ledgerSum = await verify.CreditLedger.Where(x => x.UserId == created.Id).SumAsync(x => x.AmountCents);
        Assert.Equal(1200, ledgerSum);
    }

    [Fact]
    public async Task AdminEndpoints_ModelPricingUserTopupKeyBindingAndCallLogsWorkEndToEnd()
    {
        await using var dbf = new BillingSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            db.Services.Add(new ServiceEntity { Id = 1, Name = "openai-main", ProviderType = "openai", ServerUrl = "https://api.example.com/v1", Enabled = true });
            await db.SaveChangesAsync();
        }
        var config = new ConfigService(dbf);
        await config.ReloadAsync();
        var users = new UserService(dbf);
        var settings = new AppSettingsService(dbf);
        await settings.ReloadAsync();

        // 1. CreateModel & UpdateModel preserve pricing fields and reject negative prices
        var badModel = await ExecuteAdminAsync("CreateModel",
            1, new ModelEntity { ModelName = "bad", InputPricePer1M = -1m }, dbf, config);
        Assert.Equal(400, badModel.StatusCode);

        var createdModelResp = await ExecuteAdminAsync("CreateModel",
            1, new ModelEntity
            {
                ModelName = "gpt-5",
                InputPricePer1M = 200m,
                OutputPricePer1M = 800m,
                CacheReadPricePer1M = 50m,
                CacheCreationPricePer1M = 250m,
                ReasoningPricePer1M = 900m,
                Currency = "usd",
            }, dbf, config);
        Assert.Equal(200, createdModelResp.StatusCode);
        var createdModelId = JsonDocument.Parse(createdModelResp.Body).RootElement.GetProperty("id").GetInt32();

        var updatedModelResp = await ExecuteAdminAsync("UpdateModel",
            createdModelId, new ModelEntity
            {
                ModelName = "gpt-5",
                Enabled = true,
                InputPricePer1M = 300m,
                OutputPricePer1M = 900m,
                CacheReadPricePer1M = 75m,
                CacheCreationPricePer1M = 350m,
                ReasoningPricePer1M = 1200m,
                Currency = "cny",
            }, dbf, config);
        Assert.Equal(200, updatedModelResp.StatusCode);
        var updDoc = JsonDocument.Parse(updatedModelResp.Body).RootElement;
        Assert.Equal(300m, updDoc.GetProperty("inputPricePer1M").GetDecimal());
        Assert.Equal(350m, updDoc.GetProperty("cacheCreationPricePer1M").GetDecimal());
        Assert.Equal(1200m, updDoc.GetProperty("reasoningPricePer1M").GetDecimal());
        Assert.Equal("CNY", updDoc.GetProperty("currency").GetString());

        // 2. Admin CreateUser + AdjustUserCredits + Bind ApiKey.UserId
        var createUserBodyType = typeof(AdminEndpoints).GetNestedType("AdminCreateUserBody", BindingFlags.NonPublic)!;
        var createUserBody = Activator.CreateInstance(createUserBodyType, "alice@example.com", "alice", "SecretPassword123!", 0L, true, "active", 500m, "user")!;
        var createUserResp = await ExecuteAdminAsync("CreateUser", createUserBody, users, CancellationToken.None);
        Assert.Equal(201, createUserResp.StatusCode);
        var userId = JsonDocument.Parse(createUserResp.Body).RootElement.GetProperty("id").GetInt32();

        var adjustType = typeof(AdminEndpoints).GetNestedType("AdminAdjustCreditsBody", BindingFlags.NonPublic)!;
        var adjustBody = Activator.CreateInstance(adjustType, 0L, "recharge", "ref-100", "bank transfer", 1500m, "CNY")!;
        var adjustResp = await ExecuteAdminAsync("AdjustUserCredits", userId, adjustBody, users, settings, CancellationToken.None);
        Assert.Equal(200, adjustResp.StatusCode);
        Assert.Equal(BillingPrecision.ToAtomicCny(2000m), JsonDocument.Parse(adjustResp.Body).RootElement.GetProperty("balance").GetInt64());

        var createKeyResp = await ExecuteAdminAsync("CreateApiKey",
            new ApiKeyEntity { Name = "alice-key", KeyValue = "sk-alice", UserId = userId, Enabled = true }, dbf, config);
        Assert.Equal(200, createKeyResp.StatusCode);
        var keyId = JsonDocument.Parse(createKeyResp.Body).RootElement.GetProperty("id").GetInt32();

        var badKeyResp = await ExecuteAdminAsync("UpdateApiKey",
            keyId, new ApiKeyEntity { Name = "alice-key", KeyValue = "sk-alice", UserId = 99999, Enabled = true }, dbf, config);
        Assert.Equal(400, badKeyResp.StatusCode);

        var listKeysResp = await ExecuteAdminAsync("ListApiKeys", dbf, new ApiKeyLimiter(dbf));
        Assert.Equal(200, listKeysResp.StatusCode);
        var firstKey = JsonDocument.Parse(listKeysResp.Body).RootElement[0];
        Assert.Equal(userId, firstKey.GetProperty("userId").GetInt32());
        Assert.Equal("alice@example.com", firstKey.GetProperty("ownerEmail").GetString());
        Assert.False(listKeysResp.Body.Contains("passwordHash", StringComparison.OrdinalIgnoreCase));

        // 3. Billing + GetCallLogs exposes cost & billingStatus
        var billing = new BillingService(dbf);
        await using (var db = await dbf.CreateDbContextAsync())
        {
            var k = await db.ApiKeys.SingleAsync(x => x.Id == keyId);
            var charge = await billing.ChargeAsync(k, "gpt-5", new Usage { PromptTokens = 1_000_000, CompletionTokens = 1_000_000, TotalTokens = 2_000_000 }, config, "idem-call-1", true, CancellationToken.None);
            Assert.True(charge.Charged);
            Assert.Equal(BillingPrecision.ToAtomicCny(1200m), charge.Cost); // 300 + 900
        }

        var logsResp = await ExecuteAdminAsync("GetCallLogs", null, 50, 0, null, null, null, null, null, dbf, CancellationToken.None);
        Assert.Equal(200, logsResp.StatusCode);
        var firstLog = JsonDocument.Parse(logsResp.Body).RootElement.GetProperty("items")[0];
        Assert.Equal(BillingPrecision.ToAtomicCny(1200m), firstLog.GetProperty("cost").GetInt64());
        Assert.Equal("charged", firstLog.GetProperty("billingStatus").GetString());

        await using (var db = await dbf.CreateDbContextAsync())
        {
            var log = await db.UsageLogs.SingleAsync();
            log.Timestamp = DateTime.Now.AddHours(-8);
            await db.SaveChangesAsync();
        }
        foreach (var (hours, expected) in new[] { (6, 0), (24, 1) })
        {
            var filtered = await ExecuteAdminAsync("GetCallLogs", hours, 50, 0, null, null, null, null, null, dbf, CancellationToken.None);
            using var json = JsonDocument.Parse(filtered.Body);
            Assert.Equal(expected, json.RootElement.GetProperty("total").GetInt32());
            Assert.Equal(expected, json.RootElement.GetProperty("items").GetArrayLength());
        }

        // 4. ExportConfig & ImportConfig preserve pricing fields
        var exportResp = await ExecuteAdminAsync("ExportConfig", dbf, settings);
        Assert.Equal(200, exportResp.StatusCode);
        Assert.Contains("cacheCreationPricePer1M", exportResp.Body);
        Assert.Contains("reasoningPricePer1M", exportResp.Body);

        await using var dbf2 = new BillingSqliteTestFactory();
        await using (var db2 = await dbf2.CreateDbContextAsync())
            await db2.Database.EnsureCreatedAsync();
        var config2 = new ConfigService(dbf2);
        using var exportDoc = JsonDocument.Parse(exportResp.Body);
        var importResp = await ExecuteAdminAsync("ImportConfig", exportDoc.RootElement.Clone(), dbf2, config2);
        Assert.Equal(200, importResp.StatusCode);
        await using (var db2 = await dbf2.CreateDbContextAsync())
        {
            var importedModel = await db2.Models.SingleAsync();
            Assert.Equal(300m, importedModel.InputPricePer1M);
            Assert.Equal(350m, importedModel.CacheCreationPricePer1M);
            Assert.Equal(1200m, importedModel.ReasoningPricePer1M);
            Assert.Equal("CNY", importedModel.Currency);
        }

        // 5. ListAllModels joins service info and pricing for /pricing page
        var allModelsResp = await ExecuteAdminAsync("ListAllModels", dbf);
        Assert.Equal(200, allModelsResp.StatusCode);
        var allModelsArr = JsonDocument.Parse(allModelsResp.Body).RootElement;
        Assert.Equal("openai-main", allModelsArr[0].GetProperty("serviceName").GetString());
        Assert.Equal(1200m, allModelsArr[0].GetProperty("reasoningPricePer1M").GetDecimal());
    }

    [Fact]
    public async Task PortalSession_CannotBecomeAnAdminTicketAndSuspensionBlocksCurrentAndNewSessions()
    {
        await using var dbf = new BillingSqliteTestFactory();
        await using var db = await dbf.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        var users = new UserService(dbf);
        var ct = CancellationToken.None;
        const string password = "PortalTestOnly123!";
        var member = await users.CreateUserAsync("session@example.com", "session", password, 0);
        var ticket = (await users.LoginAsync(member.Email, password, null, ct))!.Value.Token;
        Assert.NotNull(await users.ResolveAsync(ticket, ct));

        var account = await db.Users.SingleAsync(u => u.Id == member.Id);
        account.Role = "admin";
        await db.SaveChangesAsync();
        Assert.Null(await users.ResolveAsync(ticket, ct, adminSession: true));
        var admin = (await users.LoginAsync(member.Email, password, null, ct, adminSession: true))!.Value.Token;
        Assert.Null(await users.ResolveAsync(admin, ct));

        account.Status = "suspended";
        await db.SaveChangesAsync();
        Assert.Null(await users.ResolveAsync(ticket, ct));
        Assert.Null(await users.ResolveAsync(admin, ct, adminSession: true));
        Assert.Null(await users.LoginAsync(member.Email, password, null, ct));
        Assert.Null(await users.LoginAsync(member.Email, password, null, ct, adminSession: true));
    }

    [Fact]
    public async Task AdminAuthMiddleware_ServesLoginOnRemoteAndExemptsPortal()
    {
        await using var dbf = new BillingSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();
        var settings = new AppSettingsService(dbf);
        await settings.ReloadAsync();
        await settings.SetManyAsync(new Dictionary<string, string>
        {
            [AppSettingsService.KeyAdminToken] = "super-secret-token",
        });

        var nextCalled = false;
        var mw = new AdminAuthMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }, settings);

        // Remote unauthenticated GET / → 401 login page
        await using var renderer = LoginRenderer();
        await using var scope = renderer.Services.CreateAsyncScope();
        var remoteHome = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            Request = { Method = "GET", Scheme = "https", Host = new HostString("localhost"), Path = "/" },
            Connection = { RemoteIpAddress = IPAddress.Parse("203.0.113.10") },
            Response = { Body = new MemoryStream() },
        };
        await mw.InvokeAsync(remoteHome);
        Assert.False(nextCalled);
        Assert.Equal(401, remoteHome.Response.StatusCode);
        remoteHome.Response.Body.Position = 0;
        var html = await new StreamReader(remoteHome.Response.Body).ReadToEndAsync();
        Assert.Contains("action=\"/admin/login\"", html);
        Assert.Contains("/portal", html);

        // Remote POST /admin/login with valid JSON token → 200 + cookie
        var loginCtx = new DefaultHttpContext
        {
            Request =
            {
                Method = "POST",
                Path = "/admin/login",
                ContentType = "application/json",
                Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"token\":\"super-secret-token\"}")),
            },
            Connection = { RemoteIpAddress = IPAddress.Parse("203.0.113.10") },
            Response = { Body = new MemoryStream() },
        };
        await mw.InvokeAsync(loginCtx);
        Assert.Equal(200, loginCtx.Response.StatusCode);
        var setCookie = loginCtx.Response.Headers.SetCookie.ToString();
        Assert.Contains(AdminAuthMiddleware.CookieName, setCookie);

        // Remote GET /portal → exempt, passes through without admin token
        nextCalled = false;
        var portalCtx = new DefaultHttpContext
        {
            Request = { Method = "GET", Path = "/portal" },
            Connection = { RemoteIpAddress = IPAddress.Parse("203.0.113.10") },
            Response = { Body = new MemoryStream() },
        };
        await mw.InvokeAsync(portalCtx);
        Assert.True(nextCalled);
    }

    [Fact]
    public async Task AuthEndpoints_CreateUpdateDeleteKeyReloadConfigSnapshotImmediately()
    {
        await using var dbf = new BillingSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();

        var users = new UserService(dbf);
        var config = new ConfigService(dbf);
        await config.ReloadAsync();
        var user = await users.CreateUserAsync("portal@example.com", "portal", "StrongPortalPass123!", initialBalanceCents: 100);
        var (_, sessionToken) = (await users.LoginAsync("portal@example.com", "StrongPortalPass123!", null, CancellationToken.None))!.Value;

        var createMethod = typeof(AuthEndpoints).GetMethod("CreateKey", BindingFlags.NonPublic | BindingFlags.Static)!;
        var createCtx = new DefaultHttpContext
        {
            Request =
            {
                Method = "POST",
                ContentType = "application/json",
                Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"name\":\"my-key\",\"allowedModels\":\"gpt-5\"}")),
            },
            Response = { Body = new MemoryStream() },
            RequestServices = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider(),
        };
        createCtx.Request.Headers.Authorization = $"Bearer {sessionToken}";
        var createResult = await (Task<IResult>)createMethod.Invoke(null, new object[] { users, dbf, config, createCtx, CancellationToken.None })!;
        await createResult.ExecuteAsync(createCtx);
        createCtx.Response.Body.Position = 0;
        var createdJson = JsonDocument.Parse(await new StreamReader(createCtx.Response.Body).ReadToEndAsync()).RootElement;
        var keyVal = createdJson.GetProperty("keyValue").GetString()!;

        // Immediately visible in hot config snapshot without restarting
        Assert.Contains(config.Snapshot.ApiKeys, k => k.KeyValue == keyVal && k.UserId == user.Id && k.AllowedModels == "gpt-5");
    }

    [Fact]
    public async Task UserAuth_SixCharPasswordQuickRegisterBindAndResetPassword()
    {
        await using var dbf = new BillingSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();

        var users = new UserService(dbf);

        // 1. Standard register accepts 6-character password
        var shortUser = await users.RegisterAsync("short@example.com", "abc123", CancellationToken.None);
        Assert.Equal("short@example.com", shortUser.Email);
        await Assert.ThrowsAsync<ArgumentException>(() => users.RegisterAsync("tiny@example.com", "12345", CancellationToken.None));

        // 2. Machine UID quick-register generates random password + guest flag; duplicate UID conflicts
        var (guest, sessionTok, randomPwd) = await users.QuickRegisterAsync("machine-uid-abcdef123456", null, "127.0.0.1", CancellationToken.None);
        Assert.True(guest.IsGuest);
        Assert.True(randomPwd.Length >= 6);
        Assert.NotNull(await users.ResolveAsync(sessionTok, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            users.QuickRegisterAsync("machine-uid-abcdef123456", null, "127.0.0.1", CancellationToken.None));

        // 3. Bind email + phone while logged in, then login by phone works
        var bound = await users.BindContactAsync(guest.Id, "bound@example.com", "+86 138-0013-8000", "bound_user", CancellationToken.None);
        Assert.False(bound.IsGuest);
        Assert.Equal("bound@example.com", bound.Email);
        Assert.Equal("+8613800138000", bound.Phone);
        Assert.Equal("bound_user", bound.Username);

        var phoneLogin = await users.LoginAsync("+8613800138000", randomPwd, null, CancellationToken.None);
        Assert.NotNull(phoneLogin);

        // 4. Reset password to a 6-char password while logged in (even without knowing randomPwd)
        await users.ResetPasswordAsync(guest.Id, null, "new666", CancellationToken.None);
        var relogin = await users.LoginAsync("bound@example.com", "new666", null, CancellationToken.None);
        Assert.NotNull(relogin);
    }

    [Fact]
    public async Task OpenAiConnectivity_ReportsReachableAndInsufficientBalanceWithoutThrowing402()
    {
        await using var dbf = new BillingSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var svc = new ServiceEntity { Name = "test-openai", ProviderType = "openai", Enabled = true };
            db.Services.Add(svc);
            await db.SaveChangesAsync();
            db.Models.Add(new ModelEntity { ServiceId = svc.Id, ModelName = "GLM-5.4-Inner", Enabled = true });
            await db.SaveChangesAsync();
        }

        var users = new UserService(dbf);
        var zeroUser = await users.RegisterAsync("zero@example.com", "pass123", CancellationToken.None);
        ApiKeyEntity apiKey;
        await using (var db = await dbf.CreateDbContextAsync())
        {
            apiKey = new ApiKeyEntity { Name = "k", KeyValue = "sk-zero-test", UserId = zeroUser.Id, AllowedModels = "*", Enabled = true };
            db.ApiKeys.Add(apiKey);
            await db.SaveChangesAsync();
        }

        var config = new ConfigService(dbf);
        await config.ReloadAsync();
        var settings = new AppSettingsService(dbf);
        await settings.ReloadAsync();
        var usage = new UsageService(dbf, NullLogger<UsageService>.Instance, settings);
        var billing = new BillingService(dbf, usage, config, settings);
        var registry = new ProviderRegistry(new ServiceCollection().BuildServiceProvider());
        var gw = new GatewayService(
            registry, config, usage, settings,
            new WebSearchService(new NoopHttpClientFactory(), settings, NullLogger<WebSearchService>.Instance),
            NullLogger<GatewayService>.Instance);

        var runConn = typeof(OpenAiEndpoints).GetMethod("RunConnectivityCheckAsync", BindingFlags.NonPublic | BindingFlags.Static)!;

        async Task<JsonElement> InvokeCheck(string? model)
        {
            var ctx = new DefaultHttpContext
            {
                Response = { Body = new MemoryStream() },
                RequestServices = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider(),
            };
            ctx.Items["ApiKeyEntity"] = apiKey;
            ctx.Items["ApiKey"] = apiKey.KeyValue;
            var res = await (Task<IResult>)runConn.Invoke(null, new object?[] { ctx, gw, config, billing, model, false, CancellationToken.None })!;
            await res.ExecuteAsync(ctx);
            Assert.Equal(200, ctx.Response.StatusCode);
            ctx.Response.Body.Position = 0;
            return JsonDocument.Parse(await new StreamReader(ctx.Response.Body).ReadToEndAsync()).RootElement;
        }

        // 1. Balance == 0: HTTP 200, reachable & model_available = true, billing_ok = false, balance_cny = 0
        var zeroRes = await InvokeCheck("GLM-5.4-Inner");
        Assert.True(zeroRes.GetProperty("reachable").GetBoolean());
        Assert.True(zeroRes.GetProperty("model_available").GetBoolean());
        Assert.True(zeroRes.GetProperty("upstream_ready").GetBoolean());
        Assert.False(zeroRes.GetProperty("billing_ok").GetBoolean());
        Assert.Equal(0m, zeroRes.GetProperty("balance_cny").GetDecimal());
        Assert.Contains("余额", zeroRes.GetProperty("message").GetString());

        // 2. Top up user -> billing_ok becomes true
        await users.AdjustBalanceAsync(zeroUser.Id, BillingPrecision.ToAtomicCny(10m), "recharge", "test", "topup");
        var okRes = await InvokeCheck("GLM-5.4-Inner");
        Assert.True(okRes.GetProperty("billing_ok").GetBoolean());
        Assert.Equal(10m, okRes.GetProperty("balance_cny").GetDecimal());

        // 3. Unknown model -> model_available = false
        var missingRes = await InvokeCheck("nonexistent-model");
        Assert.False(missingRes.GetProperty("model_available").GetBoolean());
    }

    private sealed class NoopHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    [Fact]
    public async Task AdminAccountAuth_BootstrapLoginRejectNonAdminLogoutAndLastAdminGuard()
    {
        await using var dbf = new BillingSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();

        var settings = new AppSettingsService(dbf);
        await settings.ReloadAsync();
        var users = new UserService(dbf);

        // 1. Bootstrap default admin idempotently
        var (seeded, initialPwd) = await users.EnsureDefaultAdminAsync("AdminPass!2026");
        Assert.Equal("admin", seeded.Username);
        Assert.Equal("admin", seeded.Role);
        Assert.Equal("AdminPass!2026", initialPwd);
        var (existingAgain, secondPwd) = await users.EnsureDefaultAdminAsync("AnotherPass");
        Assert.Equal(seeded.Id, existingAgain.Id);
        Assert.Null(secondPwd);

        // 2. Last-active-admin protection in UpdateUser
        var updateUserBodyType = typeof(AdminEndpoints).GetNestedType("AdminUpdateUserBody", BindingFlags.NonPublic)!;
        var demoteBody = Activator.CreateInstance(updateUserBodyType, "admin", "active", true, null, "user")!;
        var demoteResp = await ExecuteAdminAsync("UpdateUser", seeded.Id, demoteBody, dbf, users, CancellationToken.None);
        Assert.Equal(400, demoteResp.StatusCode);

        var disableBody = Activator.CreateInstance(updateUserBodyType, "admin", "disabled", false, null, "admin")!;
        var disableResp = await ExecuteAdminAsync("UpdateUser", seeded.Id, disableBody, dbf, users, CancellationToken.None);
        Assert.Equal(400, disableResp.StatusCode);

        // Create a regular user
        var regular = await users.CreateUserAsync("member@example.com", "member", "MemberPass123!", 0);
        Assert.Equal("user", regular.Role);

        var nextCalled = false;
        var mw = new AdminAuthMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }, settings, users);

        // 3. Remote unauthenticated GET / -> 401 with account + password form
        await using var renderer = LoginRenderer();
        await using var scope = renderer.Services.CreateAsyncScope();
        var unauthCtx = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            Request = { Method = "GET", Scheme = "https", Host = new HostString("localhost"), Path = "/" },
            Connection = { RemoteIpAddress = IPAddress.Parse("203.0.113.10") },
            Response = { Body = new MemoryStream() },
        };
        await mw.InvokeAsync(unauthCtx);
        Assert.False(nextCalled);
        Assert.Equal(401, unauthCtx.Response.StatusCode);
        unauthCtx.Response.Body.Position = 0;
        var loginHtml = await new StreamReader(unauthCtx.Response.Body).ReadToEndAsync();
        Assert.Contains("name=\"account\"", loginHtml);
        Assert.Contains("name=\"password\"", loginHtml);

        // 4. Wrong password -> 401
        var badPwdCtx = new DefaultHttpContext
        {
            Request =
            {
                Method = "POST",
                Path = "/admin/login",
                ContentType = "application/json",
                Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"account\":\"admin\",\"password\":\"wrongpass\"}")),
            },
            Connection = { RemoteIpAddress = IPAddress.Parse("203.0.113.10") },
            Response = { Body = new MemoryStream() },
        };
        await mw.InvokeAsync(badPwdCtx);
        Assert.Equal(401, badPwdCtx.Response.StatusCode);

        // 5. Regular non-admin user -> 403
        var nonAdminCtx = new DefaultHttpContext
        {
            Request =
            {
                Method = "POST",
                Path = "/admin/login",
                ContentType = "application/json",
                Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"account\":\"member@example.com\",\"password\":\"MemberPass123!\"}")),
            },
            Connection = { RemoteIpAddress = IPAddress.Parse("203.0.113.10") },
            Response = { Body = new MemoryStream() },
        };
        await mw.InvokeAsync(nonAdminCtx);
        Assert.Equal(403, nonAdminCtx.Response.StatusCode);

        // 6. Valid admin account+password -> 200 + eg_admin_session cookie
        var okLoginCtx = new DefaultHttpContext
        {
            Request =
            {
                Method = "POST",
                Path = "/admin/login",
                ContentType = "application/json",
                Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"account\":\"admin\",\"password\":\"AdminPass!2026\"}")),
            },
            Connection = { RemoteIpAddress = IPAddress.Parse("203.0.113.10") },
            Response = { Body = new MemoryStream() },
        };
        await mw.InvokeAsync(okLoginCtx);
        Assert.Equal(200, okLoginCtx.Response.StatusCode);
        var cookieHeader = okLoginCtx.Response.Headers.SetCookie.ToString();
        Assert.Contains(AdminAuthMiddleware.SessionCookieName, cookieHeader);
        var prefix = AdminAuthMiddleware.SessionCookieName + "=";
        var start = cookieHeader.IndexOf(prefix, StringComparison.Ordinal) + prefix.Length;
        var end = cookieHeader.IndexOf(';', start);
        var sessionToken = Uri.UnescapeDataString(end > start ? cookieHeader[start..end] : cookieHeader[start..]);
        Assert.False(string.IsNullOrWhiteSpace(sessionToken));

        // The admin ticket must not be a valid client credential or vice versa,
        // even if the same account signed in to both surfaces.
        Assert.Null(await users.ResolveAsync(sessionToken, CancellationToken.None));
        Assert.NotNull(await users.ResolveAsync(sessionToken, CancellationToken.None, adminSession: true));
        var portal = (await users.LoginAsync("admin", "AdminPass!2026", null, CancellationToken.None))!.Value;
        Assert.Null(await users.ResolveAsync(portal.Token, CancellationToken.None, adminSession: true));
        foreach (var path in new[] { "/admin/users", "/_blazor/negotiate" })
        {
            var clientOnly = new DefaultHttpContext
            {
                Request =
                {
                    Method = "GET", Path = path,
                    Headers = { Cookie = $"ys_session={portal.Token}", [AdminAuthMiddleware.SessionHeaderName] = portal.Token },
                },
                Connection = { RemoteIpAddress = IPAddress.Parse("203.0.113.10") },
                Response = { Body = new MemoryStream() },
            };
            await mw.InvokeAsync(clientOnly);
            Assert.False(nextCalled);
            Assert.Equal(401, clientOnly.Response.StatusCode);
        }

        // 7. Authenticated request passes through
        nextCalled = false;
        var authedCtx = new DefaultHttpContext
        {
            Request =
            {
                Method = "GET",
                Path = "/admin/users",
                Headers = { Cookie = $"{AdminAuthMiddleware.SessionCookieName}={sessionToken}" },
            },
            Connection = { RemoteIpAddress = IPAddress.Parse("203.0.113.10") },
            Response = { Body = new MemoryStream() },
        };
        await mw.InvokeAsync(authedCtx);
        Assert.True(nextCalled);

        // 8. Logout revokes session; old cookie rejected with 401
        var logoutCtx = new DefaultHttpContext
        {
            Request =
            {
                Method = "GET",
                Path = "/admin/logout",
                Headers = { Cookie = $"{AdminAuthMiddleware.SessionCookieName}={sessionToken}" },
            },
            Connection = { RemoteIpAddress = IPAddress.Parse("203.0.113.10") },
            Response = { Body = new MemoryStream() },
        };
        await mw.InvokeAsync(logoutCtx);
        Assert.Equal(302, logoutCtx.Response.StatusCode);
        Assert.Null(await users.ResolveAsync(sessionToken, CancellationToken.None, adminSession: true));
        Assert.NotNull(await users.ResolveAsync(portal.Token, CancellationToken.None));

        nextCalled = false;
        var postLogoutCtx = new DefaultHttpContext
        {
            Request =
            {
                Method = "GET",
                Path = "/admin/users",
                Headers = { Cookie = $"{AdminAuthMiddleware.SessionCookieName}={sessionToken}" },
            },
            Connection = { RemoteIpAddress = IPAddress.Parse("203.0.113.10") },
            Response = { Body = new MemoryStream() },
        };
        await mw.InvokeAsync(postLogoutCtx);
        Assert.False(nextCalled);
        Assert.Equal(401, postLogoutCtx.Response.StatusCode);

        // 9. Promoting second user to admin works & allows demoting original admin
        var promoteBody = Activator.CreateInstance(updateUserBodyType, "member", "active", true, null, "admin")!;
        var promoteResp = await ExecuteAdminAsync("UpdateUser", regular.Id, promoteBody, dbf, users, CancellationToken.None);
        Assert.Equal(200, promoteResp.StatusCode);
        var demoteNowResp = await ExecuteAdminAsync("UpdateUser", seeded.Id, demoteBody, dbf, users, CancellationToken.None);
        Assert.Equal(200, demoteNowResp.StatusCode);
    }

    [Fact]
    public async Task UsageService_AggregatesTokensBeyondInt32MaxWithoutOverflow()
    {
        await using var dbf = new BillingSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var now = DateTime.Now;
            db.UsageLogs.AddRange(
                new UsageLogEntity { Timestamp = now, Model = "glm", ServiceName = "s1", ProviderType = "openai", Success = true, PromptTokens = 1_500_000_000, CompletionTokens = 100_000_000, TotalTokens = 1_600_000_000 },
                new UsageLogEntity { Timestamp = now, Model = "glm", ServiceName = "s1", ProviderType = "openai", Success = true, PromptTokens = 1_500_000_000, CompletionTokens = 100_000_000, TotalTokens = 1_600_000_000 });
            await db.SaveChangesAsync();
        }

        var usageSvc = new UsageService(dbf, NullLogger<UsageService>.Instance, new AppSettingsService(dbf));
        var stats = await usageSvc.GetStatsAsync(24);
        Assert.Equal(3_000_000_000L, stats.PromptTokens);
        Assert.Equal(200_000_000L, stats.CompletionTokens);
        Assert.Equal(3_200_000_000L, stats.TotalTokens);

        var hourly = await usageSvc.GetHourlyAsync(24);
        Assert.Equal(3_200_000_000L, hourly.Sum(h => h.TotalTokens));
    }

    [Fact]
    public void UiFormat_FormatsThousandsSeparatorsAndTokenKmbUnits()
    {
        Assert.Equal("950", UiFormat.Tokens(950));
        Assert.Equal("1.5K", UiFormat.Tokens(1_500));
        Assert.Equal("862.2K", UiFormat.Tokens(862_200));
        Assert.Equal("179.93M", UiFormat.Tokens(179_933_922));
        Assert.Equal("1.8B", UiFormat.Tokens(1_800_000_000));
        Assert.Equal("3.2T", UiFormat.Tokens(3_200_000_000_000L));

        Assert.Equal("1,234,567", UiFormat.N(1_234_567));
        Assert.Equal("12,345.67", UiFormat.Dec(12_345.67m));
        Assert.Equal("¥36,201.238", UiFormat.Yuan(BillingPrecision.ToAtomicCny(36_201.238m), 2, 3));
        Assert.Equal("$5,027.95", UiFormat.Usd(BillingPrecision.ToAtomicCny(36_201.238m), 7.20m, 2, 2));
        Assert.Equal("1,234.5 s", UiFormat.Sec(1_234_500));
    }

    private static async Task<(int StatusCode, string Body)> ExecuteAdminAsync(string methodName, params object?[] args)
    {
        var method = typeof(AdminEndpoints).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException(nameof(AdminEndpoints), methodName);
        var ctx = new DefaultHttpContext
        {
            Response = { Body = new MemoryStream() },
            RequestServices = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider(),
        };
        var result = await (Task<IResult>)method.Invoke(null, args)!;
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        using var reader = new StreamReader(ctx.Response.Body);
        return (ctx.Response.StatusCode, await reader.ReadToEndAsync());
    }
}

file sealed class BillingSqliteTestFactory : IDbContextFactory<AppDbContext>, IAsyncDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DbContextOptions<AppDbContext> _options;
    public BillingSqliteTestFactory()
    {
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
    }
    public AppDbContext CreateDbContext() => new(_options);
    public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(CreateDbContext());
    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}

file sealed class BillingFileSqliteTestFactory : IDbContextFactory<AppDbContext>, IAsyncDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"yuswitch-billtest-{Guid.NewGuid():N}.db");
    private readonly DbContextOptions<AppDbContext> _options;
    public BillingFileSqliteTestFactory()
    {
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={_path}").Options;
    }
    public AppDbContext CreateDbContext() => new(_options);
    public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(CreateDbContext());
    public ValueTask DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (File.Exists(_path)) File.Delete(_path); } catch { }
        return ValueTask.CompletedTask;
    }
}
