using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using YuSwitch.Data;
using YuSwitch.Data.Entities;
using YuSwitch.Endpoints;
using YuSwitch.Gateway;
using YuSwitch.Models;
using YuSwitch.Providers;
using YuSwitch.Providers.OpenAI;
using YuSwitch.Services;

namespace YuSwitch.Tests;

public class Sub2ApiBillingFeaturesTests
{
    [Fact]
    public void BillingPrecision_SupportsTenDecimalsAndUsdCnyConversion()
    {
        // 0.0000015000 CNY = 15,000 atomic units (sub-fen precision)
        var atomic = BillingPrecision.ToAtomicCny(0.0000015m);
        Assert.Equal(15_000L, atomic);
        Assert.Equal(0.0000015m, BillingPrecision.ToCny(atomic));

        // 1 USD @ 7.20 CNY/USD = 7.20 CNY -> 72,000,000,000 atomic
        var usdInCny = BillingPrecision.ConvertCurrencyAmount(1.0m, "USD", 7.20m);
        Assert.Equal(7.20m, usdInCny);
        var usdAtomic = BillingPrecision.ToAtomicCny(usdInCny);
        Assert.Equal(72_000_000_000L, usdAtomic);
        Assert.Equal(1.0m, BillingPrecision.ToUsd(usdAtomic, 7.20m));
        Assert.Equal("¥0.0000015", BillingPrecision.FormatCny(atomic, minDecimals: 2, maxDecimals: 10));
    }

    [Fact]
    public void PricingCatalog_ResolvesThreeLayersLongContextAndServiceMultiplier()
    {
        var catalog = new List<ModelPriceEntity>
        {
            new()
            {
                ModelName = "custom-model",
                Currency = "USD",
                InputPricePer1M = 2.0m,
                OutputPricePer1M = 10.0m,
                CacheReadPricePer1M = 0.2m,
                LongContextThreshold = 1000,
                LongContextInputMultiplier = 2.0m,
                LongContextOutputMultiplier = 1.5m,
            },
        };

        // Layer 3: Built-in prefix fallback ("claude-sonnet-4-20250514" -> "claude-sonnet-4")
        var fallback = PricingCatalogService.Resolve("claude-sonnet-4-20250514", null, catalog);
        Assert.NotNull(fallback);
        Assert.Equal("fallback", fallback!.Source);
        Assert.Equal(3.00m, fallback.InputPricePer1M);

        // Layer 2: Catalog hit when service model has zero prices
        var zeroSvcModel = new ModelEntity { ModelName = "custom-model", ServiceId = 1 };
        var fromCatalog = PricingCatalogService.Resolve("custom-model", zeroSvcModel, catalog)!;
        Assert.Equal("catalog", fromCatalog.Source);

        // Layer 1: Explicit service override wins
        var overrideModel = new ModelEntity { ModelName = "custom-model", ServiceId = 1, Currency = "CNY", InputPricePer1M = 5m, OutputPricePer1M = 20m };
        var fromService = PricingCatalogService.Resolve("custom-model", overrideModel, catalog)!;
        Assert.Equal("service", fromService.Source);
        Assert.Equal("CNY", fromService.Currency);

        // Long context + rateMultiplier + serviceCostMultiplier calculation
        // context = 1500 > 1000 threshold -> input 2*2 = $4/1M, output 10*1.5 = $15/1M
        // Base (1500 in, 500 out) in USD: (1500*4 + 500*15)/1e6 = $0.0135 -> @7.2 = 0.0972 CNY
        var bd = BillingService.CalculateCostBreakdown(
            fromCatalog,
            new Usage { PromptTokens = 1500, CompletionTokens = 500 },
            usdToCnyRate: 7.20m,
            rateMultiplier: 1.5m,
            serviceCostMultiplier: 0.6m);

        Assert.True(bd.LongContextApplied);
        Assert.Equal(BillingPrecision.ToAtomicCny(0.0972m), bd.BaseCost);
        Assert.Equal(BillingPrecision.ToAtomicCny(0.1458m), bd.ActualCost);   // * 1.5
        Assert.Equal(BillingPrecision.ToAtomicCny(0.05832m), bd.UpstreamCost); // * 0.6
    }

    [Fact]
    public async Task PricingCatalog_ImportLiteLlmJson_ImportsNormalizedPer1MPrices()
    {
        await using var dbf = new Sub2ApiSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();

        var json = """
        {
          "sample_spec": { "input_cost_per_token": 0.0001 },
          "openai/gpt-test-1": {
            "mode": "chat",
            "input_cost_per_token": 0.0000025,
            "output_cost_per_token": 0.00001,
            "cache_read_input_token_cost": 0.00000025,
            "cache_creation_input_token_cost": 0.000003125
          }
        }
        """;

        var res = await PricingCatalogService.ImportLiteLlmJsonAsync(dbf, json, overwriteExisting: true);
        Assert.Equal(1, res.Added);

        await using var verify = await dbf.CreateDbContextAsync();
        var item = await verify.ModelCatalog.SingleAsync(x => x.ModelName == "openai/gpt-test-1");
        Assert.Equal("USD", item.Currency);
        Assert.Equal(2.5m, item.InputPricePer1M);
        Assert.Equal(10m, item.OutputPricePer1M);
        Assert.Equal(0.25m, item.CacheReadPricePer1M);
        Assert.Equal(3.125m, item.CacheCreationPricePer1M);
        Assert.Equal("catalog", PricingCatalogService.Resolve("gpt-test-1", null, new[] { item })!.Source);
    }

    [Fact]
    public async Task Groups_PeakUserOverrideAndKeySpendQuotasWorkEndToEnd()
    {
        await using var dbf = new Sub2ApiSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var grp = new GroupEntity
            {
                Id = 10,
                Name = "vip",
                Enabled = true,
                RateMultiplier = 1.2m,
                PeakRateEnabled = true,
                PeakStart = "00:00",
                PeakEnd = "23:59",
                PeakRateMultiplier = 1.5m,
                RpmLimit = 2,
            };
            db.Groups.Add(grp);
            var user = new UserEntity { Email = "vip@example.com", Username = "vip", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(100m), Status = "active" };
            db.Users.Add(user);
            await db.SaveChangesAsync();

            // User override base rate 0.8 * peak 1.5 = 1.2x effective rate
            db.UserGroupRates.Add(new UserGroupRateEntity { UserId = user.Id, GroupId = grp.Id, RateMultiplier = 0.8m });
            db.ApiKeys.Add(new ApiKeyEntity
            {
                Name = "vip-key",
                KeyValue = "sk-vip",
                UserId = user.Id,
                GroupId = grp.Id,
                Enabled = true,
                QuotaLimit = BillingPrecision.ToAtomicCny(3.0m), // allows max 3 CNY total
            });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "upstream-a", CostMultiplier = 0.5m, Enabled = true });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "m-cny", Currency = "CNY", InputPricePer1M = 1_000_000m, Enabled = true });
            await db.SaveChangesAsync();
        }

        var config = new ConfigService(dbf);
        await config.ReloadAsync();
        var settings = new AppSettingsService(dbf);
        await settings.ReloadAsync();
        var billing = new BillingService(dbf, config: config, settings: settings);
        var limiter = new ApiKeyLimiter(dbf, config);

        var key = config.Snapshot.ApiKeys.Single();
        var grpSnap = config.FindGroup(key.GroupId)!;

        // Peak window covers now (unless exactly 23:59:xx, use explicit local time at noon for determinism too)
        var (_, _, effNoon) = config.ResolveRateMultiplier(key.UserId, grpSnap, new DateTime(2026, 6, 1, 12, 0, 0));
        Assert.Equal(1.2m, effNoon); // 0.8 * 1.5

        // Group RPM = 2 check via ApiKeyLimiter
        Assert.True((await limiter.CheckAsync(key, IPAddress.Loopback, CancellationToken.None)).Allowed);
        Assert.True((await limiter.CheckAsync(key, IPAddress.Loopback, CancellationToken.None)).Allowed);
        var thirdRpm = await limiter.CheckAsync(key, IPAddress.Loopback, CancellationToken.None);
        Assert.False(thirdRpm.Allowed);
        Assert.Equal(429, thirdRpm.Status);

        // Charge 2 tokens -> Base = 2 CNY. If current local time is outside 23:59, PeakRate=1.5 -> eff=1.2 -> Actual = 2.4 CNY
        var expectedRate = grpSnap.PeakMultiplierAt(DateTime.Now) * 0.8m;
        var charge1 = await billing.ChargeAsync(key, "m-cny", new Usage { PromptTokens = 2, TotalTokens = 2 }, config, "g-1", "", "tr-1", true, telemetry: new UsageLogEntity { ServiceName = "upstream-a" }, ct: CancellationToken.None);
        Assert.True(charge1.Charged);
        Assert.Equal(BillingPrecision.ToAtomicCny(2m * expectedRate), charge1.Cost);

        // The second request would exceed 3 CNY. It must leave both the
        // remaining allowance and the account balance untouched.
        var blocked = await billing.ChargeAsync(key, "m-cny", new Usage { PromptTokens = 2, TotalTokens = 2 },
            config, "g-2", "", "tr-2", true, telemetry: new UsageLogEntity { ServiceName = "upstream-a" });
        Assert.Equal("quota_exceeded", blocked.Status);
        Assert.False(blocked.Charged);
        Assert.True((await billing.PreflightAsync(key, CancellationToken.None)).Allowed);

        await using var verify = await dbf.CreateDbContextAsync();
        var storedKey = await verify.ApiKeys.SingleAsync();
        Assert.Equal(charge1.Cost, storedKey.QuotaUsed);
        Assert.Equal(BillingPrecision.ToAtomicCny(100m) - charge1.Cost, (await verify.Users.SingleAsync()).Balance);
        Assert.Single(await verify.CreditLedger.ToListAsync());
        var rejected = await verify.UsageLogs.SingleAsync(l => l.BillingStatus == "quota_exceeded");
        Assert.False(rejected.Success);
        Assert.Equal(0, rejected.Cost);
        storedKey.QuotaLimit = storedKey.QuotaUsed;
        await verify.SaveChangesAsync();
        var preflight = await billing.PreflightAsync(key, CancellationToken.None);
        Assert.False(preflight.Allowed);
        Assert.Contains("quota", preflight.Error);

        var log = await verify.UsageLogs.OrderBy(l => l.Id).FirstAsync();
        Assert.Equal("vip", log.GroupName);
        Assert.Equal("balance", log.BillingType);
        Assert.Equal(BillingPrecision.ToAtomicCny(1.0m), log.UpstreamCost); // Base 2 * 0.5
        Assert.Equal(expectedRate, log.RateMultiplier);
    }

    [Fact]
    public async Task Gateway_GroupServiceIsolationAndProfitControlFilterUpstreams()
    {
        await using var dbf = new Sub2ApiSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            // Discount group: downstream rate 0.8, min margin 0.2 -> max upstream CostMultiplier = 0.8 * 0.8 = 0.64
            db.Groups.Add(new GroupEntity
            {
                Id = 20,
                Name = "discount",
                Enabled = true,
                RateMultiplier = 0.8m,
                ServiceIdsJson = "[1,2]",
                ProfitControlEnabled = true,
                ProfitMinMargin = 0.2m,
                ProfitSafetyBuffer = 0.0m,
            });
            // Service 1: CostMultiplier 0.90 (too expensive -> vetoed!), Service 2: CostMultiplier 0.50 (allowed!), Service 3: CostMultiplier 0.10 (excluded by ServiceIdsJson!)
            db.Services.AddRange(
                new ServiceEntity { Id = 1, Name = "expensive-svc", ProviderType = "openai", ServerUrl = "https://exp.test/v1", Priority = 0, CostMultiplier = 0.90m, Enabled = true, CredentialsJson = "{\"api_key\":\"k\"}" },
                new ServiceEntity { Id = 2, Name = "cheap-svc", ProviderType = "openai", ServerUrl = "https://cheap.test/v1", Priority = 5, CostMultiplier = 0.50m, Enabled = true, CredentialsJson = "{\"api_key\":\"k\"}" },
                new ServiceEntity { Id = 3, Name = "excluded-svc", ProviderType = "openai", ServerUrl = "https://excl.test/v1", Priority = 0, CostMultiplier = 0.10m, Enabled = true, CredentialsJson = "{\"api_key\":\"k\"}" });
            db.Models.AddRange(
                new ModelEntity { ServiceId = 1, ModelName = "m", Enabled = true },
                new ModelEntity { ServiceId = 2, ModelName = "m", Enabled = true },
                new ModelEntity { ServiceId = 3, ModelName = "m", Enabled = true });
            await db.SaveChangesAsync();
        }

        var config = new ConfigService(dbf);
        await config.ReloadAsync();
        var settings = new AppSettingsService(dbf);
        await settings.ReloadAsync();

        var hitHosts = new List<string>();
        var handler = new RoutingStubHandler(req =>
        {
            hitHosts.Add(req.RequestUri!.Host);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"1\",\"object\":\"chat.completion\",\"model\":\"m\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}", Encoding.UTF8, "application/json"),
            };
        });
        var sp = new ServiceCollection().BuildServiceProvider();
        var registry = new ProviderRegistry(sp);
        registry.Register("openai", (svc, _) => new OpenAIProvider(new HttpClient(handler), svc));
        using var usage = new UsageService(dbf, NullLogger<UsageService>.Instance, settings);
        var gw = new GatewayService(registry, config, usage, settings,
            new WebSearchService(new StaticHttpClientFactory(handler), settings, NullLogger<WebSearchService>.Instance),
            NullLogger<GatewayService>.Instance);

        var res = await gw.ChatAsync(new ChatRequest
        {
            Model = "m",
            BillingGroupId = 20,
            Messages = new() { new ChatMessage { Role = "user", Content = "hi" } },
        }, "k", CancellationToken.None);

        Assert.Equal("m", res.Model);
        Assert.Equal(new[] { "cheap.test" }, hitHosts);

        // If Service 2 is disabled so only Service 1 (>0.64) remains, profit control raises ServiceCapacityException
        await using (var db = await dbf.CreateDbContextAsync())
        {
            var s2 = await db.Services.SingleAsync(s => s.Id == 2);
            s2.Enabled = false;
            await db.SaveChangesAsync();
        }
        await config.ReloadAsync();
        await Assert.ThrowsAsync<ServiceCapacityException>(() => gw.ChatAsync(new ChatRequest
        {
            Model = "m",
            BillingGroupId = 20,
            Messages = new() { new ChatMessage { Role = "user", Content = "hi" } },
        }, "k", CancellationToken.None));
    }

    [Fact]
    public async Task Subscriptions_PurchaseConsumeWindowsAndEnforceDailyQuotaWithoutTouchingBalance()
    {
        await using var dbf = new Sub2ApiSqliteTestFactory();
        int userId;
        int planId;
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var grp = new GroupEntity
            {
                Id = 30,
                Name = "pro-sub",
                Enabled = true,
                SubscriptionType = "subscription",
                DailyLimitCny = BillingPrecision.ToAtomicCny(5.0m),
                WeeklyLimitCny = BillingPrecision.ToAtomicCny(20.0m),
                MonthlyLimitCny = BillingPrecision.ToAtomicCny(50.0m),
                RateMultiplier = 1.0m,
            };
            db.Groups.Add(grp);
            var plan = new SubscriptionPlanEntity
            {
                GroupId = 30,
                Name = "月卡 ¥29.9",
                PriceCny = BillingPrecision.ToAtomicCny(29.9m),
                ValidityDays = 30,
                ForSale = true,
            };
            db.SubscriptionPlans.Add(plan);
            var user = new UserEntity
            {
                Email = "sub@example.com",
                Username = "subuser",
                PasswordHash = "x",
                Balance = BillingPrecision.ToAtomicCny(100m),
                Status = "active",
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            userId = user.Id;
            planId = plan.Id;

            db.ApiKeys.Add(new ApiKeyEntity { Name = "sub-key", KeyValue = "sk-sub", UserId = userId, GroupId = 30, Enabled = true });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "s", Enabled = true });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "m-sub", Currency = "CNY", InputPricePer1M = 1_000_000m, Enabled = true });
            await db.SaveChangesAsync();
        }

        var subSvc = new SubscriptionService(dbf);
        var purchaseId = Guid.NewGuid();
        var stale = await subSvc.PurchasePlanAsync(userId, planId, operationId: purchaseId, planVersion: "outdated");
        Assert.Equal("plan_changed", stale.Status);
        var purchase = await subSvc.PurchasePlanAsync(userId, planId, operationId: purchaseId);
        Assert.True(purchase.Ok);
        Assert.Equal(BillingPrecision.ToAtomicCny(70.1m), purchase.NewBalance);
        Assert.NotNull(purchase.Subscription);
        var retry = await subSvc.PurchasePlanAsync(userId, planId, operationId: purchaseId);
        Assert.True(retry.Ok);
        Assert.Equal(purchase.NewBalance, retry.NewBalance);
        Assert.Equal(purchase.Subscription.ExpiresAt, retry.Subscription!.ExpiresAt);
        var conflict = await subSvc.PurchasePlanAsync(userId, planId + 1, operationId: purchaseId);
        Assert.Equal("operation_conflict", conflict.Status);

        var config = new ConfigService(dbf);
        await config.ReloadAsync();
        var billing = new BillingService(dbf, config: config);
        var key = config.Snapshot.ApiKeys.Single();

        // Preflight passes
        var pre1 = await billing.PreflightAsync(key, CancellationToken.None);
        Assert.True(pre1.Allowed);

        // Consume 5 tokens (= 5 CNY, hits DailyLimitCny = 5 CNY) -> balance stays 70.1 CNY!
        var charge = await billing.ChargeAsync(key, "m-sub", new Usage { PromptTokens = 5, TotalTokens = 5 }, config, "sub-req-1", true, CancellationToken.None);
        Assert.True(charge.Charged);
        Assert.Equal(BillingPrecision.ToAtomicCny(5.0m), charge.Cost);

        await using (var verify = await dbf.CreateDbContextAsync())
        {
            var u = await verify.Users.SingleAsync(x => x.Id == userId);
            Assert.Equal(BillingPrecision.ToAtomicCny(70.1m), u.Balance);
            var sub = await verify.UserSubscriptions.SingleAsync(x => x.UserId == userId);
            Assert.Equal(BillingPrecision.ToAtomicCny(5.0m), sub.DailyUsage);
            Assert.Equal(BillingPrecision.ToAtomicCny(5.0m), sub.WeeklyUsage);
            Assert.Equal(BillingPrecision.ToAtomicCny(5.0m), sub.MonthlyUsage);
            var log = await verify.UsageLogs.SingleAsync();
            Assert.Equal("subscription", log.BillingType);
            Assert.Equal(sub.Id, log.SubscriptionId);
        }

        // Next preflight fails daily quota
        var pre2 = await billing.PreflightAsync(key, CancellationToken.None);
        Assert.False(pre2.Allowed);
        Assert.Contains("daily", pre2.Error);

        // Admin resets daily usage -> preflight recovers
        var subId = purchase.Subscription!.Id;
        await subSvc.ResetUsageAsync(subId, resetDaily: true, resetWeekly: false, resetMonthly: false);
        var pre3 = await billing.PreflightAsync(key, CancellationToken.None);
        Assert.True(pre3.Allowed);
    }

    [Fact]
    public async Task AdminBillingEndpoints_CrudCatalogGroupsUserRatesPlansAndResetWork()
    {
        await using var dbf = new Sub2ApiSqliteTestFactory();
        int userId;
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var user = new UserEntity { Email = "adminbill@example.com", Username = "ab", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(50m) };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            userId = user.Id;
        }
        var config = new ConfigService(dbf);
        await config.ReloadAsync();
        var subSvc = new SubscriptionService(dbf);

        // Upsert Catalog Price
        var upsertRes = await ExecuteBillingAdminAsync("UpsertCatalog", new ModelPriceEntity
        {
            ModelName = "glm-5",
            Currency = "CNY",
            InputPricePer1M = 4.0m,
            OutputPricePer1M = 16.0m,
            CacheReadPricePer1M = 0.8m,
            LongContextThreshold = 128000,
            LongContextInputMultiplier = 2.0m,
            LongContextOutputMultiplier = 1.5m,
        }, dbf, config, CancellationToken.None);
        Assert.Equal(200, upsertRes.StatusCode);
        Assert.Contains(config.Snapshot.CatalogPrices, p => p.ModelName == "glm-5" && p.Currency == "CNY" && p.InputPricePer1M == 4.0m);

        // Create subscription group
        var grpType = typeof(AdminBillingEndpoints).GetNestedType("GroupBody", BindingFlags.NonPublic)!;
        var grpBody = Activator.CreateInstance(
            grpType,
            "team-sub", "desc", true, 1.0m,
            false, "", "", 1.0m,
            "subscription", (decimal?)10m, (decimal?)50m, (decimal?)150m, 30,
            new List<int>(), false, 60,
            false, 0m, 0m)!;
        var grpRes = await ExecuteBillingAdminAsync("CreateGroup", grpBody, dbf, config, CancellationToken.None);
        Assert.Equal(201, grpRes.StatusCode);
        var groupId = JsonDocument.Parse(grpRes.Body).RootElement.GetProperty("id").GetInt32();

        // Set user rate override in group
        var ovType = typeof(AdminBillingEndpoints).GetNestedType("UserGroupRateBody", BindingFlags.NonPublic)!;
        var ovBody = Activator.CreateInstance(ovType, userId, (decimal?)0.75m)!;
        var ovRes = await ExecuteBillingAdminAsync("UpsertUserGroupRate", groupId, ovBody, dbf, config, CancellationToken.None);
        Assert.Equal(200, ovRes.StatusCode);
        Assert.Contains(config.Snapshot.UserGroupRates, r => r.UserId == userId && r.GroupId == groupId && r.RateMultiplier == 0.75m);

        // Assign subscription to user
        var assignType = typeof(AdminBillingEndpoints).GetNestedType("AssignSubBody", BindingFlags.NonPublic)!;
        var assignBody = Activator.CreateInstance(assignType, groupId, 14, "gift")!;
        var assignRes = await ExecuteBillingAdminAsync("AssignUserSubscription", userId, assignBody, subSvc, CancellationToken.None);
        Assert.Equal(200, assignRes.StatusCode);
        var subJson = JsonDocument.Parse(assignRes.Body).RootElement;
        Assert.Equal("active", subJson.GetProperty("status").GetString());
    }

    [Fact]
    public async Task ExplicitUpstreamProcurementPriceAndProfitStatsEndpoint_ReconcileMarginsAndLosses()
    {
        await using var dbf = new Sub2ApiSqliteTestFactory();
        int u1Id;
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            // Catalog selling price: 10 CNY/1M input, 20 CNY/1M output
            db.ModelCatalog.Add(new ModelPriceEntity
            {
                ModelName = "glm-5.4",
                Currency = "CNY",
                InputPricePer1M = 10_000m,
                OutputPricePer1M = 20_000m,
            });
            // Channel A: explicit procurement 2_000 CNY/1M input, 4_000 CNY/1M output (uses catalog for downstream sale!)
            // Channel B: high cost (CostMultiplier = 2.0 on fallback, causing intentional negative-margin call to verify loss tracking)
            db.Services.AddRange(
                new ServiceEntity { Id = 1, Name = "chan-cheap", ProviderType = "openai", CostMultiplier = 1.0m, Enabled = true },
                new ServiceEntity { Id = 2, Name = "chan-loss", ProviderType = "openai", CostMultiplier = 2.0m, Enabled = true });
            db.Models.AddRange(
                new ModelEntity
                {
                    ServiceId = 1,
                    ModelName = "glm-5.4",
                    Enabled = true,
                    Currency = "CNY",
                    InputPricePer1M = 0m, // use ModelCatalog (10k/20k CNY) for downstream price
                    OutputPricePer1M = 0m,
                    UpstreamCurrency = "CNY",
                    UpstreamInputPricePer1M = 2_000m,
                    UpstreamOutputPricePer1M = 4_000m,
                },
                new ModelEntity
                {
                    ServiceId = 2,
                    ModelName = "glm-5.4",
                    Enabled = true,
                    Currency = "CNY",
                    InputPricePer1M = 10_000m,
                    OutputPricePer1M = 20_000m,
                });

            var user = new UserEntity { Email = "profit@example.com", Username = "p", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(500m), Status = "active" };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            u1Id = user.Id;

            db.ApiKeys.Add(new ApiKeyEntity { Name = "k-p", KeyValue = "sk-p", UserId = u1Id, Enabled = true });
            await db.SaveChangesAsync();
        }

        var config = new ConfigService(dbf);
        await config.ReloadAsync();
        var billing = new BillingService(dbf, config: config);
        var key = config.Snapshot.ApiKeys.Single();

        // Call 1 via chan-cheap: 1000 in + 500 out -> Sale = 10 + 10 = 20 CNY; Upstream = 2 + 2 = 4 CNY; Profit = +16 CNY
        var c1 = await billing.ChargeAsync(
            key, "glm-5.4",
            new Usage { PromptTokens = 1000, CompletionTokens = 500, TotalTokens = 1500 },
            config, "prof-1", "", "tr-1", true,
            telemetry: new UsageLogEntity { ServiceName = "chan-cheap" },
            ct: CancellationToken.None);
        Assert.True(c1.Charged);
        Assert.Equal(BillingPrecision.ToAtomicCny(20m), c1.Cost);

        // Call 2 via chan-loss: 1000 in + 0 out -> Sale = 10 CNY; Upstream = 10 * 2.0 = 20 CNY; Profit = -10 CNY (loss!)
        var c2 = await billing.ChargeAsync(
            key, "glm-5.4",
            new Usage { PromptTokens = 1000, CompletionTokens = 0, TotalTokens = 1000 },
            config, "prof-2", "", "tr-2", true,
            telemetry: new UsageLogEntity { ServiceName = "chan-loss" },
            ct: CancellationToken.None);
        Assert.True(c2.Charged);
        Assert.Equal(BillingPrecision.ToAtomicCny(10m), c2.Cost);

        // Verify ProfitStats endpoint
        var statsResp = await ExecuteBillingAdminAsync(
            "GetProfitStats", 24, (string?)null, (string?)null, (int?)null, (string?)null, dbf, CancellationToken.None);
        Assert.Equal(200, statsResp.StatusCode);

        using var doc = JsonDocument.Parse(statsResp.Body);
        var root = doc.RootElement;
        var summary = root.GetProperty("summary");
        Assert.Equal(2, summary.GetProperty("requests").GetInt32());
        Assert.Equal(BillingPrecision.ToAtomicCny(30m), summary.GetProperty("balanceRevenue").GetInt64());
        Assert.Equal(BillingPrecision.ToAtomicCny(24m), summary.GetProperty("totalUpstreamCost").GetInt64()); // 4 + 20
        Assert.Equal(BillingPrecision.ToAtomicCny(6m), summary.GetProperty("balanceProfit").GetInt64());     // 30 - 24
        Assert.Equal(20.0m, summary.GetProperty("balanceMarginPct").GetDecimal());
        Assert.Equal(1, summary.GetProperty("lossRequests").GetInt32());
        Assert.Equal(BillingPrecision.ToAtomicCny(10m), summary.GetProperty("lossAmount").GetInt64());

        var bySvc = root.GetProperty("byService").EnumerateArray().ToList();
        var cheapSvc = bySvc.Single(x => x.GetProperty("key").GetString() == "chan-cheap");
        Assert.Equal(BillingPrecision.ToAtomicCny(16m), cheapSvc.GetProperty("profit").GetInt64());
        Assert.Equal(80.0m, cheapSvc.GetProperty("marginPct").GetDecimal());

        var lossSvc = bySvc.Single(x => x.GetProperty("key").GetString() == "chan-loss");
        Assert.Equal(BillingPrecision.ToAtomicCny(-10m), lossSvc.GetProperty("profit").GetInt64());
    }

    [Fact]
    public async Task AnthropicMessages_StreamAndNonStream_NormalizeAndEmitCacheReadTokens()
    {
        await using var dbf = new Sub2ApiSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var user = new UserEntity { Email = "cachemsg@example.com", Username = "cm", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(100m), Status = "active" };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            db.ApiKeys.Add(new ApiKeyEntity { Name = "k-msg", KeyValue = "sk-msg", UserId = user.Id, Enabled = true });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "oai", ProviderType = "openai", ServerUrl = "https://example.test/v1", Enabled = true, CredentialsJson = "{\"api_key\":\"k\"}" });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "glm-cache", Enabled = true, Currency = "CNY", InputPricePer1M = 1m, CacheReadPricePer1M = 0.2m, OutputPricePer1M = 2m });
            await db.SaveChangesAsync();
        }
        var config = new ConfigService(dbf);
        await config.ReloadAsync();
        var settings = new AppSettingsService(dbf);
        var billing = new BillingService(dbf, config: config, settings: settings);
        var key = config.Snapshot.ApiKeys.Single();

        // Simulate OpenAI upstream returning prompt_tokens inclusive of cached_tokens (153291 total = 779 new + 152512 cached)
        var handler = new RoutingStubHandler(req =>
        {
            var body = req.Content is null ? "" : req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (body.Contains("\"stream\":true"))
            {
                const string sse =
                    "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"model\":\"glm-cache\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"hello\"},\"finish_reason\":null}]}\n\n" +
                    "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"model\":\"glm-cache\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":153291,\"completion_tokens\":50,\"total_tokens\":153341,\"prompt_tokens_details\":{\"cached_tokens\":152512}}}\n\n" +
                    "data: [DONE]\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
            }
            const string json = "{\"id\":\"c2\",\"object\":\"chat.completion\",\"model\":\"glm-cache\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":20,\"total_tokens\":1020,\"prompt_tokens_details\":{\"cached_tokens\":800}}}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        });

        var sp = new ServiceCollection().BuildServiceProvider();
        var registry = new ProviderRegistry(sp);
        registry.Register("openai", (svc, _) => new OpenAIProvider(new HttpClient(handler), svc));
        using var usage = new UsageService(dbf, NullLogger<UsageService>.Instance, settings);
        var gw = new GatewayService(registry, config, usage, settings,
            new WebSearchService(new StaticHttpClientFactory(handler), settings, NullLogger<WebSearchService>.Instance),
            NullLogger<GatewayService>.Instance);

        var handleMethod = typeof(AnthropicEndpoints).GetMethod("HandleMessages", BindingFlags.NonPublic | BindingFlags.Static)!;

        // 1. Streaming /v1/messages -> message_delta must report input_tokens=779 and cache_read_input_tokens=152512
        var streamCtx = new DefaultHttpContext
        {
            Request =
            {
                Method = "POST",
                ContentType = "application/json",
                Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"model\":\"glm-cache\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}")),
            },
            Response = { Body = new MemoryStream() },
            RequestServices = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider(),
        };
        streamCtx.Items["ApiKey"] = key.KeyValue;
        streamCtx.Items["ApiKeyEntity"] = key;
        streamCtx.Items["ApiKeyName"] = key.Name;
        await (await (Task<IResult>)handleMethod.Invoke(null!, new object[] { streamCtx, gw, config, billing, CancellationToken.None })!).ExecuteAsync(streamCtx);
        streamCtx.Response.Body.Position = 0;
        var sseText = await new StreamReader(streamCtx.Response.Body).ReadToEndAsync();
        Assert.Contains("\"cache_read_input_tokens\":152512", sseText);
        Assert.Contains("\"input_tokens\":779", sseText);

        // 2. Non-streaming /v1/messages -> JSON must report input_tokens=200 (1000-800) and cache_read_input_tokens=800
        var nonStreamCtx = new DefaultHttpContext
        {
            Request =
            {
                Method = "POST",
                ContentType = "application/json",
                Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"model\":\"glm-cache\",\"stream\":false,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}")),
            },
            Response = { Body = new MemoryStream() },
            RequestServices = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider(),
        };
        nonStreamCtx.Items["ApiKey"] = key.KeyValue;
        nonStreamCtx.Items["ApiKeyEntity"] = key;
        nonStreamCtx.Items["ApiKeyName"] = key.Name;
        await (await (Task<IResult>)handleMethod.Invoke(null!, new object[] { nonStreamCtx, gw, config, billing, CancellationToken.None })!).ExecuteAsync(nonStreamCtx);
        nonStreamCtx.Response.Body.Position = 0;
        var nsJson = JsonDocument.Parse(await new StreamReader(nonStreamCtx.Response.Body).ReadToEndAsync()).RootElement.GetProperty("usage");
        Assert.Equal(200, nsJson.GetProperty("input_tokens").GetInt32());
        Assert.Equal(800, nsJson.GetProperty("cache_read_input_tokens").GetInt32());
    }

    [Fact]
    public async Task ApiKeyMiddleware_TracksLiveInFlightConcurrencyAndEnforcesMaxCap()
    {
        await using var dbf = new Sub2ApiSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            db.ApiKeys.Add(new ApiKeyEntity { Name = "conc-key", KeyValue = "sk-conc", Enabled = true, MaxConcurrency = 2 });
            await db.SaveChangesAsync();
        }
        var config = new ConfigService(dbf);
        await config.ReloadAsync();
        var settings = new AppSettingsService(dbf);
        var limiter = new ApiKeyLimiter(dbf, config);
        var billing = new BillingService(dbf, config: config, settings: settings);
        var key = config.Snapshot.ApiKeys.Single();

        var enteredTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;

        var mw = new YuSwitch.Middleware.ApiKeyAuthMiddleware(async _ =>
        {
            if (Interlocked.Increment(ref active) == 2)
                enteredTwo.TrySetResult();
            await releaseGate.Task;
            Interlocked.Decrement(ref active);
        }, config, settings, limiter, NullLogger<YuSwitch.Middleware.ApiKeyAuthMiddleware>.Instance, billing);

        DefaultHttpContext MakeReq() => new()
        {
            Connection = { RemoteIpAddress = IPAddress.Loopback },
            Request = { Method = "POST", Path = "/v1/messages", Headers = { ["x-api-key"] = "sk-conc" } },
            Response = { Body = new MemoryStream() },
        };

        var t1 = mw.InvokeAsync(MakeReq());
        var t2 = mw.InvokeAsync(MakeReq());
        await enteredTwo.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Live in-flight count is 2 while t1 & t2 are active
        Assert.Equal(2, limiter.GetInFlight(key.Id));
        Assert.Equal(2, limiter.TotalInFlight());

        // Admin concurrency snapshot endpoint reports live 2
        var getConc = typeof(AdminEndpoints).GetMethod("GetApiKeysConcurrency", BindingFlags.NonPublic | BindingFlags.Static)!;
        var concRes = (IResult)getConc.Invoke(null, new object[] { limiter, config })!;
        var concHttp = new DefaultHttpContext { Response = { Body = new MemoryStream() }, RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        await concRes.ExecuteAsync(concHttp);
        concHttp.Response.Body.Position = 0;
        var concDoc = JsonDocument.Parse(await new StreamReader(concHttp.Response.Body).ReadToEndAsync()).RootElement;
        Assert.Equal(2, concDoc.GetProperty("totalInFlight").GetInt32());

        // 3rd concurrent request exceeds MaxConcurrency=2 -> rejected with 429
        var ctx3 = MakeReq();
        await mw.InvokeAsync(ctx3);
        Assert.Equal(429, ctx3.Response.StatusCode);

        // Release active requests -> in-flight count cleanly returns to 0
        releaseGate.SetResult();
        await Task.WhenAll(t1, t2);
        Assert.Equal(0, limiter.GetInFlight(key.Id));
        Assert.Equal(0, limiter.TotalInFlight());
    }

    private static async Task<(int StatusCode, string Body)> ExecuteBillingAdminAsync(string methodName, params object?[] args)
    {
        var method = typeof(AdminBillingEndpoints).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException(nameof(AdminBillingEndpoints), methodName);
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

file sealed class Sub2ApiSqliteTestFactory : IDbContextFactory<AppDbContext>, IAsyncDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DbContextOptions<AppDbContext> _options;
    public Sub2ApiSqliteTestFactory()
    {
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
    }
    public AppDbContext CreateDbContext() => new(_options);
    public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(CreateDbContext());
    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}

file sealed class RoutingStubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(responder(request));
}

file sealed class StaticHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}
