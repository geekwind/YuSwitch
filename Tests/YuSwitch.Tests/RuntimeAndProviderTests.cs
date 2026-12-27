using System.Net;
using System.Text;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using YuSwitch.Endpoints;
using YuSwitch.Data.Entities;
using YuSwitch.Gateway;
using YuSwitch.Models;
using YuSwitch.Providers.OpenAI;
using YuSwitch.Services;

namespace YuSwitch.Tests;

public class RuntimeAndProviderTests
{
    [Fact]
    public async Task BillingService_ChargesOnceAndRejectsInsufficientBalance()
    {
        await using var dbf = new SqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var user = new UserEntity { Email = "billing@example.com", Username = "billing", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(10m), Status = "active" };
            var key = new ApiKeyEntity { Name = "user", KeyValue = "sk-user", UserId = 1 };
            db.Users.Add(user); await db.SaveChangesAsync(); key.UserId = user.Id; db.ApiKeys.Add(key);
            db.Services.Add(new ServiceEntity { Id = 1, Name = "svc", Enabled = true });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "test", Enabled = true, InputPricePer1M = 1_000_000, Currency = "CNY" });
            await db.SaveChangesAsync();
        }
        var config = new ConfigService(dbf); await config.ReloadAsync();
        var billing = new BillingService(dbf);
        await using (var db = await dbf.CreateDbContextAsync())
        {
            var key = await db.ApiKeys.SingleAsync();
            var first = await billing.ChargeAsync(key, "test", new Usage { PromptTokens = 1, TotalTokens = 1 }, config, "req-1", true, CancellationToken.None);
            var dup = await billing.ChargeAsync(key, "test", new Usage { PromptTokens = 1, TotalTokens = 1 }, config, "req-1", true, CancellationToken.None);
            Assert.Equal("charged", first.Status); Assert.Equal("duplicate", dup.Status);
            var u = await db.Users.SingleAsync(); Assert.Equal(BillingPrecision.ToAtomicCny(9m), u.Balance); Assert.Single(await db.UsageLogs.ToListAsync());
        }
    }

    [Fact]
    public async Task BillingService_ConcurrentChargesOnlyOneWins()
    {
        await using var dbf = new SqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync()) { await db.Database.EnsureCreatedAsync(); db.Users.Add(new UserEntity { Email = "c@example.com", Username = "c", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(3m) }); await db.SaveChangesAsync(); var u = await db.Users.SingleAsync(); db.ApiKeys.Add(new ApiKeyEntity { Name = "c", KeyValue = "sk-c", UserId = u.Id }); db.Services.Add(new ServiceEntity { Id = 1, Name = "s" }); db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "m", InputPricePer1M = 1_000_000, Currency = "CNY" }); await db.SaveChangesAsync(); }
        var config = new ConfigService(dbf); await config.ReloadAsync(); var billing = new BillingService(dbf);
        await using var db2 = await dbf.CreateDbContextAsync(); var key = await db2.ApiKeys.SingleAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => billing.ChargeAsync(key, "m", new Usage { PromptTokens = 1, TotalTokens = 1 }, config, "concurrent-" + i, true, CancellationToken.None)));
        Assert.Equal(3, results.Count(x => x.Status == "charged"));
        Assert.Equal(7, results.Count(x => x.Status == "insufficient_balance"));
    }
    [Fact]
    public async Task BillingService_ConcurrentDuplicateRequestIdCreatesOneChargeAndLog()
    {
        await using var dbf = new SqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(new UserEntity { Email = "dup@example.com", Username = "dup", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(10m) });
            await db.SaveChangesAsync();
            var user = await db.Users.SingleAsync();
            db.ApiKeys.Add(new ApiKeyEntity { Name = "dup", KeyValue = "sk-dup", UserId = user.Id });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "s" });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "m", InputPricePer1M = 1_000_000, Currency = "CNY" });
            await db.SaveChangesAsync();
        }
        var config = new ConfigService(dbf); await config.ReloadAsync();
        var billing = new BillingService(dbf);
        await using var db2 = await dbf.CreateDbContextAsync();
        var key = await db2.ApiKeys.SingleAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            billing.ChargeAsync(key, "m", new Usage { PromptTokens = 1, TotalTokens = 1 }, config, "same-request", true, CancellationToken.None)));
        Assert.Single(results, x => x.Status == "charged");
        Assert.Equal(9, results.Count(x => x.Status == "duplicate"));
        await using var verify = await dbf.CreateDbContextAsync();
        Assert.Single(await verify.UsageLogs.Where(x => x.IdempotencyKey == "same-request").ToListAsync());
    }

    [Fact]
    public async Task ApiKeyLimiter_QpmAllowsOnlyConfiguredBurstUnderConcurrency()
    {
        var limiter = new ApiKeyLimiter(new ThrowingDbContextFactory());
        var key = new ApiKeyEntity { Id = 42, Name = "limited", KeyValue = "sk-limited", QpmLimit = 3 };
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            limiter.CheckAsync(key, IPAddress.Loopback, CancellationToken.None)));
        Assert.Equal(3, results.Count(x => x.Allowed));
        Assert.Equal(7, results.Count(x => !x.Allowed && x.Status == 429));
    }

    [Fact]
    public void ConcurrencyLease_ReleasesTheSemaphoreItAcquiredAfterHotChange()
    {
        var state = new ServiceRuntimeState(1);
        Assert.True(state.TryEnter(new LimitConfig { Concurrency = 1 }, out var first));
        Assert.True(state.TryEnter(new LimitConfig { Concurrency = 2 }, out var second));
        var ex = Record.Exception(() => first!.Dispose());
        Assert.Null(ex);
        second!.Dispose();
    }

    [Fact]
    public async Task OpenAiStream_ExtractsToolCallsAndFinishReasonOnRawFastPath()
    {
        const string sse = "data: {\"id\":\"x\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"web_search\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" + "data: [DONE]\n\n";
        var handler = new StubHandler(sse);
        using var http = new HttpClient(handler);
        var service = new ServiceEntity { ServerUrl = "https://example.test/v1", CredentialsJson = "{\"api_key\":\"k\"}" };
        var provider = new OpenAIProvider(http, service);
        var request = new ChatRequest { Model = "gpt-test", ClientModel = "gpt-test", OriginalPayload = Encoding.UTF8.GetBytes("{}") };
        var chunks = new List<StreamChunk>();
        await foreach (var chunk in provider.StreamAsync(request)) chunks.Add(chunk);
        Assert.Single(chunks);
        Assert.Equal("tool_calls", chunks[0].Choices![0].FinishReason);
        Assert.Equal("web_search", chunks[0].Choices![0].Delta.ToolCalls![0].Function.Name);
    }

    [Fact]
    public async Task ClaudeListModels_UsesGetV1Models()
    {
        var handler = new StubHandler("{\"data\":[{\"id\":\"claude-test\"}],\"has_more\":false}", HttpMethod.Get);
        using var http = new HttpClient(handler);
        var service = new ServiceEntity { ServerUrl = "https://example.test", ProviderType = "claude", CredentialsJson = "{\"api_key\":\"k\"}" };
        var provider = new YuSwitch.Providers.Claude.ClaudeProvider(http, service);
        var models = await provider.ListModelsAsync();
        Assert.Single(models);
        Assert.Equal("claude-test", models[0].Id);
    }

    [Fact]
    public async Task ApiKeyAuth_RemoteWithoutKey_FailsClosedUnlessOpenGatewayEnabled()
    {
        var dbf = new ThrowingDbContextFactory();
        var config = new ConfigService(dbf);
        var settings = new AppSettingsService(dbf);
        var limiter = new ApiKeyLimiter(dbf);
        var nextCalled = false;
        var middleware = new YuSwitch.Middleware.ApiKeyAuthMiddleware(
            ctx => { nextCalled = true; return Task.CompletedTask; },
            config, settings, limiter, NullLogger<YuSwitch.Middleware.ApiKeyAuthMiddleware>.Instance, new BillingService(dbf));

        var denied = new DefaultHttpContext();
        denied.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.2");
        denied.Request.Path = "/v1/chat/completions";
        await middleware.InvokeAsync(denied);
        Assert.Equal(401, denied.Response.StatusCode);
        Assert.False(nextCalled);

        SetSettingsCache(settings, new Dictionary<string, string>
        {
            [AppSettingsService.KeyAllowOpenGateway] = "true"
        });
        nextCalled = false;
        var allowed = new DefaultHttpContext();
        allowed.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.2");
        allowed.Request.Path = "/v1/chat/completions";
        await middleware.InvokeAsync(allowed);
        Assert.True(nextCalled);
        Assert.Equal(200, allowed.Response.StatusCode);
        Assert.Equal("open", allowed.Items["ApiKeyName"]);
    }

    [Fact]
    public async Task ResponsesStream_UpstreamFailureBeforeFirstChunk_Returns404BeforeSseStarts()
    {
        var dbf = new ThrowingDbContextFactory();
        var config = new ConfigService(dbf);
        var settings = new AppSettingsService(dbf);
        var registry = new YuSwitch.Providers.ProviderRegistry(new ServiceCollection().BuildServiceProvider());
        using var usage = new UsageService(dbf, NullLogger<UsageService>.Instance, settings);
        var webSearch = new WebSearchService(new EmptyHttpClientFactory(), settings, NullLogger<WebSearchService>.Instance);
        var gateway = new GatewayService(registry, config, usage, settings, webSearch,
            NullLogger<GatewayService>.Instance);
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        ctx.RequestServices = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider();
        var req = new ResponsesRequest { Model = "missing-model", Stream = true };
        var chat = new ChatRequest { Model = req.Model, Stream = true };
        var method = typeof(ResponsesEndpoints).GetMethod("StreamResponses", BindingFlags.NonPublic | BindingFlags.Static)!;
        var idem = new BillingService.IdempotencyContext("test-request", "srv-test", false, "");
        var task = (Task<IResult>)method.Invoke(null!, new object?[] { ctx, gateway, chat, req, "open", (ApiKeyEntity?)null, new BillingService(dbf), config, idem, CancellationToken.None })!;
        var result = await task;
        await result.ExecuteAsync(ctx);
        Assert.Equal(404, ctx.Response.StatusCode);
        Assert.False(ctx.Response.HasStarted && ctx.Response.ContentType == "text/event-stream");
    }

    [Fact]
    public async Task XRequestId_IsTracingOnly_SameHeaderAcrossUsersAndRequestsChargesEachTime()
    {
        await using var dbf = new SqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var u1 = new UserEntity { Email = "u1@example.com", Username = "u1", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(100m) };
            var u2 = new UserEntity { Email = "u2@example.com", Username = "u2", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(100m) };
            db.Users.AddRange(u1, u2);
            await db.SaveChangesAsync();
            db.ApiKeys.AddRange(
                new ApiKeyEntity { Name = "k1", KeyValue = "sk-u1", UserId = u1.Id, Enabled = true },
                new ApiKeyEntity { Name = "k2", KeyValue = "sk-u2", UserId = u2.Id, Enabled = true });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "svc", ProviderType = "openai", ServerUrl = "https://example.test/v1", Enabled = true, CredentialsJson = "{\"api_key\":\"k\"}" });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "m", Enabled = true, InputPricePer1M = 1_000_000, OutputPricePer1M = 1_000_000, Currency = "CNY" });
            await db.SaveChangesAsync();
        }
        var config = new ConfigService(dbf); await config.ReloadAsync();
        var billing = new BillingService(dbf);
        var keys = config.Snapshot.ApiKeys;
        var k1 = keys.Single(k => k.Name == "k1");
        var k2 = keys.Single(k => k.Name == "k2");

        var settings = new AppSettingsService(dbf);
        var upstreamBody = "{\"id\":\"c1\",\"object\":\"chat.completion\",\"model\":\"m\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":2,\"completion_tokens\":3,\"total_tokens\":5}}";
        var factory = new CountingHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(upstreamBody, Encoding.UTF8, "application/json")
        });
        var registry = CreateOpenAiRegistry(factory);
        using var usage = new UsageService(dbf, NullLogger<UsageService>.Instance, settings);
        var gw = new GatewayService(registry, config, usage, settings, new WebSearchService(factory, settings, NullLogger<WebSearchService>.Instance), NullLogger<GatewayService>.Instance);

        var r1 = await InvokeOpenAiChatAsync(gw, config, billing, k1, "{\"model\":\"m\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}", xRequestId: "shared-trace-id");
        var r2 = await InvokeOpenAiChatAsync(gw, config, billing, k1, "{\"model\":\"m\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}", xRequestId: "shared-trace-id");
        var r3 = await InvokeOpenAiChatAsync(gw, config, billing, k2, "{\"model\":\"m\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}", xRequestId: "shared-trace-id");

        Assert.Equal(200, r1.StatusCode);
        Assert.Equal(200, r2.StatusCode);
        Assert.Equal(200, r3.StatusCode);
        Assert.Equal(3, factory.CallCount);

        await using var verify = await dbf.CreateDbContextAsync();
        var users = await verify.Users.OrderBy(u => u.Id).ToListAsync();
        Assert.Equal(BillingPrecision.ToAtomicCny(90m), users[0].Balance); // 100 - 5 - 5
        Assert.Equal(BillingPrecision.ToAtomicCny(95m), users[1].Balance); // 100 - 5
        var logs = await verify.UsageLogs.Where(l => l.RequestId == "shared-trace-id").ToListAsync();
        Assert.Equal(3, logs.Count);
        Assert.Equal(3, logs.Select(l => l.IdempotencyKey).Distinct().Count());
    }

    [Fact]
    public async Task IdempotencyKey_IsolatedByUserAndApiKey()
    {
        await using var dbf = new SqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var u1 = new UserEntity { Email = "iso1@example.com", Username = "iso1", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(100m) };
            var u2 = new UserEntity { Email = "iso2@example.com", Username = "iso2", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(100m) };
            db.Users.AddRange(u1, u2);
            await db.SaveChangesAsync();
            db.ApiKeys.AddRange(
                new ApiKeyEntity { Name = "u1-k1", KeyValue = "sk-u1-k1", UserId = u1.Id, Enabled = true },
                new ApiKeyEntity { Name = "u1-k2", KeyValue = "sk-u1-k2", UserId = u1.Id, Enabled = true },
                new ApiKeyEntity { Name = "u2-k1", KeyValue = "sk-u2-k1", UserId = u2.Id, Enabled = true });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "svc", ProviderType = "openai", ServerUrl = "https://example.test/v1", Enabled = true, CredentialsJson = "{\"api_key\":\"k\"}" });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "m", Enabled = true, InputPricePer1M = 1_000_000, OutputPricePer1M = 1_000_000, Currency = "CNY" });
            await db.SaveChangesAsync();
        }
        var config = new ConfigService(dbf); await config.ReloadAsync();
        var billing = new BillingService(dbf);
        var k1 = config.Snapshot.ApiKeys.Single(k => k.Name == "u1-k1");
        var k2 = config.Snapshot.ApiKeys.Single(k => k.Name == "u1-k2");
        var k3 = config.Snapshot.ApiKeys.Single(k => k.Name == "u2-k1");

        var settings = new AppSettingsService(dbf);
        var upstreamBody = "{\"id\":\"c1\",\"object\":\"chat.completion\",\"model\":\"m\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":0,\"total_tokens\":4}}";
        var factory = new CountingHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(upstreamBody, Encoding.UTF8, "application/json")
        });
        using var usage = new UsageService(dbf, NullLogger<UsageService>.Instance, settings);
        var gw = new GatewayService(CreateOpenAiRegistry(factory), config, usage, settings, new WebSearchService(factory, settings, NullLogger<WebSearchService>.Instance), NullLogger<GatewayService>.Instance);

        var body = "{\"model\":\"m\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}";
        Assert.Equal(200, (await InvokeOpenAiChatAsync(gw, config, billing, k1, body, idempotencyKey: "same-idem")).StatusCode);
        Assert.Equal(200, (await InvokeOpenAiChatAsync(gw, config, billing, k2, body, idempotencyKey: "same-idem")).StatusCode);
        Assert.Equal(200, (await InvokeOpenAiChatAsync(gw, config, billing, k3, body, idempotencyKey: "same-idem")).StatusCode);
        Assert.Equal(3, factory.CallCount);

        await using var verify = await dbf.CreateDbContextAsync();
        var users = await verify.Users.OrderBy(u => u.Id).ToListAsync();
        Assert.Equal(BillingPrecision.ToAtomicCny(92m), users[0].Balance); // u1 charged twice across k1 and k2 (4 + 4)
        Assert.Equal(BillingPrecision.ToAtomicCny(96m), users[1].Balance); // u2 charged once on k3 (4)
    }

    [Fact]
    public async Task IdempotencyKey_DifferentRequestReturns409AndSameRequestReplays()
    {
        await using var dbf = new SqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var u1 = new UserEntity { Email = "conf@example.com", Username = "conf", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(100m) };
            db.Users.Add(u1);
            await db.SaveChangesAsync();
            db.ApiKeys.Add(new ApiKeyEntity { Name = "k", KeyValue = "sk-conf", UserId = u1.Id, Enabled = true });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "svc", ProviderType = "openai", ServerUrl = "https://example.test/v1", Enabled = true, CredentialsJson = "{\"api_key\":\"k\"}" });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "m", Enabled = true, InputPricePer1M = 1_000_000, Currency = "CNY" });
            await db.SaveChangesAsync();
        }
        var config = new ConfigService(dbf); await config.ReloadAsync();
        var billing = new BillingService(dbf);
        var key = config.Snapshot.ApiKeys.Single();
        var settings = new AppSettingsService(dbf);
        var upstreamBody = "{\"id\":\"c1\",\"object\":\"chat.completion\",\"model\":\"m\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"hello\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":0,\"total_tokens\":5}}";
        var factory = new CountingHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(upstreamBody, Encoding.UTF8, "application/json")
        });
        using var usage = new UsageService(dbf, NullLogger<UsageService>.Instance, settings);
        var gw = new GatewayService(CreateOpenAiRegistry(factory), config, usage, settings, new WebSearchService(factory, settings, NullLogger<WebSearchService>.Instance), NullLogger<GatewayService>.Instance);

        var bodyA = "{\"model\":\"m\",\"messages\":[{\"role\":\"user\",\"content\":\"first\"}]}";
        var bodyB = "{\"model\":\"m\",\"messages\":[{\"role\":\"user\",\"content\":\"different\"}]}";

        var ok = await InvokeOpenAiChatAsync(gw, config, billing, key, bodyA, idempotencyKey: "idem-1");
        var conflict = await InvokeOpenAiChatAsync(gw, config, billing, key, bodyB, idempotencyKey: "idem-1");
        var replay = await InvokeOpenAiChatAsync(gw, config, billing, key, bodyA, idempotencyKey: "idem-1");

        Assert.Equal(200, ok.StatusCode);
        Assert.Equal(409, conflict.StatusCode);
        Assert.Equal(200, replay.StatusCode);
        Assert.Equal(upstreamBody, replay.Body);
        Assert.Equal(1, factory.CallCount); // neither conflict nor replay hit upstream

        await using var verify = await dbf.CreateDbContextAsync();
        Assert.Equal(BillingPrecision.ToAtomicCny(95m), (await verify.Users.SingleAsync()).Balance);
    }

    [Fact]
    public async Task IdempotencyKey_ConcurrentRetriesAndFailureRetry_ChargeOnce()
    {
        await using var dbf = new FileSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var u1 = new UserEntity { Email = "retry@example.com", Username = "retry", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(100m) };
            db.Users.Add(u1);
            await db.SaveChangesAsync();
            db.ApiKeys.Add(new ApiKeyEntity { Name = "k", KeyValue = "sk-retry", UserId = u1.Id, Enabled = true });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "svc", ProviderType = "openai", ServerUrl = "https://example.test/v1", Enabled = true, CredentialsJson = "{\"api_key\":\"k\"}" });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "m", Enabled = true, InputPricePer1M = 1_000_000, Currency = "CNY" });
            await db.SaveChangesAsync();
        }
        var config = new ConfigService(dbf); await config.ReloadAsync();
        var billing = new BillingService(dbf);
        var key = config.Snapshot.ApiKeys.Single();
        var settings = new AppSettingsService(dbf);
        var failFirst = true;
        var factory = new CountingHttpClientFactory(_ =>
        {
            if (failFirst)
            {
                failFirst = false;
                return new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("{\"error\":{\"message\":\"down\"}}", Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"c1\",\"object\":\"chat.completion\",\"model\":\"m\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":6,\"completion_tokens\":0,\"total_tokens\":6}}", Encoding.UTF8, "application/json")
            };
        });
        using var usage = new UsageService(dbf, NullLogger<UsageService>.Instance, settings);
        var gw = new GatewayService(CreateOpenAiRegistry(factory), config, usage, settings, new WebSearchService(factory, settings, NullLogger<WebSearchService>.Instance), NullLogger<GatewayService>.Instance);

        var body = "{\"model\":\"m\",\"messages\":[{\"role\":\"user\",\"content\":\"retry me\"}]}";
        // Attempt 1 fails upstream → idempotency record becomes 'failed' so client can retry.
        var failed = await InvokeOpenAiChatAsync(gw, config, billing, key, body, idempotencyKey: "idem-retry");
        Assert.Equal(502, failed.StatusCode);

        // Concurrent retries after failure: one executes upstream & charges, others hit 409/replay without double-charging.
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            InvokeOpenAiChatAsync(gw, config, billing, key, body, idempotencyKey: "idem-retry")));
        Assert.Contains(results, r => r.StatusCode == 200);
        Assert.All(results, r => Assert.True(r.StatusCode is 200 or 409));

        await using var verify = await dbf.CreateDbContextAsync();
        Assert.Equal(BillingPrecision.ToAtomicCny(94m), (await verify.Users.SingleAsync()).Balance);
    }

    [Fact]
    public async Task NormalResponses_ClaudeNonStreamAndStreamWithoutUsageAndEmbeddings_AllBilled()
    {
        await using var dbf = new SqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var u1 = new UserEntity { Email = "all@example.com", Username = "all", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(1000m) };
            db.Users.Add(u1);
            await db.SaveChangesAsync();
            db.ApiKeys.Add(new ApiKeyEntity { Name = "k", KeyValue = "sk-all", UserId = u1.Id, Enabled = true });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "oai", ProviderType = "openai", ServerUrl = "https://example.test/v1", Enabled = true, CredentialsJson = "{\"api_key\":\"k\"}" });
            db.Services.Add(new ServiceEntity { Id = 2, Name = "cld", ProviderType = "claude", ServerUrl = "https://example.test", Enabled = true, Priority = 1, CredentialsJson = "{\"api_key\":\"k\"}" });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "emb", Enabled = true, SupportsEmbeddings = true, InputPricePer1M = 1_000_000, Currency = "CNY" });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "oai-stream-nousage", Enabled = true, InputPricePer1M = 1_000_000, OutputPricePer1M = 1_000_000, Currency = "CNY" });
            db.Models.Add(new ModelEntity { ServiceId = 2, ModelName = "claude-test", Enabled = true, InputPricePer1M = 1_000_000, OutputPricePer1M = 1_000_000, Currency = "CNY" });
            await db.SaveChangesAsync();
        }
        var config = new ConfigService(dbf); await config.ReloadAsync();
        var billing = new BillingService(dbf);
        var key = config.Snapshot.ApiKeys.Single();
        var settings = new AppSettingsService(dbf);

        var factory = new CountingHttpClientFactory(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/embeddings"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"object\":\"list\",\"data\":[{\"object\":\"embedding\",\"index\":0,\"embedding\":[0.1]}],\"model\":\"emb\",\"usage\":{\"prompt_tokens\":10,\"total_tokens\":10}}", Encoding.UTF8, "application/json")
                };
            if (url.EndsWith("/v1/messages"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"id\":\"msg_1\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"claude-test\",\"content\":[{\"type\":\"text\",\"text\":\"hi\"}],\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":7,\"output_tokens\":3}}", Encoding.UTF8, "application/json")
                };
            // OpenAI stream omitting usage chunk
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"id\":\"s1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"hello world\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        });
        var sp = new ServiceCollection().BuildServiceProvider();
        var registry = new YuSwitch.Providers.ProviderRegistry(sp);
        registry.Register("openai", (svc, _) => new OpenAIProvider(factory.CreateClient("openai"), svc));
        registry.Register("claude", (svc, _) => new YuSwitch.Providers.Claude.ClaudeProvider(factory.CreateClient("openai"), svc));
        using var usage = new UsageService(dbf, NullLogger<UsageService>.Instance, settings);
        var gw = new GatewayService(registry, config, usage, settings, new WebSearchService(factory, settings, NullLogger<WebSearchService>.Instance), NullLogger<GatewayService>.Instance);

        // 1. Embeddings
        var embCtx = CreateHttpContext("{\"model\":\"emb\",\"input\":\"hello\"}", key);
        var embMethod = typeof(OpenAiEndpoints).GetMethod("HandleEmbeddings", BindingFlags.NonPublic | BindingFlags.Static)!;
        await (await (Task<IResult>)embMethod.Invoke(null!, new object[] { embCtx, gw, config, billing, CancellationToken.None })!).ExecuteAsync(embCtx);
        Assert.Equal(200, embCtx.Response.StatusCode);

        // 2. Claude non-streaming (TotalTokens previously 0!)
        var claudeRes = await InvokeOpenAiChatAsync(gw, config, billing, key, "{\"model\":\"claude-test\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}");
        Assert.Equal(200, claudeRes.StatusCode);

        // 3. OpenAI streaming without upstream usage chunk (fallback estimate must bill > 0)
        var streamRes = await InvokeOpenAiChatAsync(gw, config, billing, key, "{\"model\":\"oai-stream-nousage\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hello world from user\"}]}");
        Assert.Equal(200, streamRes.StatusCode);

        await using var verify = await dbf.CreateDbContextAsync();
        var balance = (await verify.Users.SingleAsync()).Balance;
        // 1000 - 10 (emb) - 10 (claude 7+3) - fallback(>0) < 980
        Assert.True(balance < BillingPrecision.ToAtomicCny(980m), $"Expected all 3 responses billed, remaining balance was {balance}");
    }

    [Fact]
    public async Task AnthropicStreamZeroOutputAndResponsesConflict_BothHandled()
    {
        await using var dbf = new SqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var u1 = new UserEntity { Email = "proto@example.com", Username = "proto", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(100m) };
            db.Users.Add(u1);
            await db.SaveChangesAsync();
            db.ApiKeys.Add(new ApiKeyEntity { Name = "k", KeyValue = "sk-proto", UserId = u1.Id, Enabled = true });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "cld", ProviderType = "claude", ServerUrl = "https://example.test", Enabled = true, CredentialsJson = "{\"api_key\":\"k\"}" });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "m-proto", Enabled = true, InputPricePer1M = 1_000_000, OutputPricePer1M = 1_000_000, Currency = "CNY" });
            await db.SaveChangesAsync();
        }
        var config = new ConfigService(dbf); await config.ReloadAsync();
        var billing = new BillingService(dbf);
        var key = config.Snapshot.ApiKeys.Single();
        var settings = new AppSettingsService(dbf);

        var factory = new CountingHttpClientFactory(req =>
        {
            var body = req.Content is null ? "" : req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (body.Contains("\"stream\":true"))
            {
                const string sse =
                    "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"m1\",\"usage\":{\"input_tokens\":6,\"output_tokens\":0}}}\n\n" +
                    "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"t1\",\"name\":\"fn\",\"input\":{}}}\n\n" +
                    "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"},\"usage\":{\"output_tokens\":0}}\n\n" +
                    "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"m2\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"m-proto\",\"content\":[{\"type\":\"text\",\"text\":\"ok\"}],\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":4,\"output_tokens\":1}}", Encoding.UTF8, "application/json")
            };
        });
        var registry = new YuSwitch.Providers.ProviderRegistry(new ServiceCollection().BuildServiceProvider());
        registry.Register("claude", (svc, _) => new YuSwitch.Providers.Claude.ClaudeProvider(factory.CreateClient("openai"), svc));
        using var usage = new UsageService(dbf, NullLogger<UsageService>.Instance, settings);
        var gw = new GatewayService(registry, config, usage, settings, new WebSearchService(factory, settings, NullLogger<WebSearchService>.Instance), NullLogger<GatewayService>.Instance);

        // 1. Anthropic stream with output_tokens=0 (previously skipped billing!)
        var antCtx = CreateHttpContext("{\"model\":\"m-proto\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}", key, idempotencyKey: "ant-stream-1");
        var antMethod = typeof(AnthropicEndpoints).GetMethod("HandleMessages", BindingFlags.NonPublic | BindingFlags.Static)!;
        await (await (Task<IResult>)antMethod.Invoke(null!, new object[] { antCtx, gw, config, billing, CancellationToken.None })!).ExecuteAsync(antCtx);
        Assert.Equal(200, antCtx.Response.StatusCode);

        // 2. Responses non-stream + 409 conflict on different body with same Idempotency-Key
        var rspMethod = typeof(ResponsesEndpoints).GetMethod("HandleResponses", BindingFlags.NonPublic | BindingFlags.Static)!;
        var rspCtx1 = CreateHttpContext("{\"model\":\"m-proto\",\"input\":\"one\"}", key, idempotencyKey: "rsp-idem");
        await (await (Task<IResult>)rspMethod.Invoke(null!, new object[] { rspCtx1, gw, config, billing, CancellationToken.None })!).ExecuteAsync(rspCtx1);
        Assert.Equal(200, rspCtx1.Response.StatusCode);

        var rspCtxConflict = CreateHttpContext("{\"model\":\"m-proto\",\"input\":\"two\"}", key, idempotencyKey: "rsp-idem");
        await (await (Task<IResult>)rspMethod.Invoke(null!, new object[] { rspCtxConflict, gw, config, billing, CancellationToken.None })!).ExecuteAsync(rspCtxConflict);
        Assert.Equal(409, rspCtxConflict.Response.StatusCode);

        await using var verify = await dbf.CreateDbContextAsync();
        // 100 - 6 (ant stream) - 5 (responses 4+1) = 89
        Assert.Equal(BillingPrecision.ToAtomicCny(89m), (await verify.Users.SingleAsync()).Balance);
    }

    [Theory]
    [InlineData(false, "{\"error\":{\"message\":\"failed\"}}", 502)]
    [InlineData(true, "data: {\"error\":{\"message\":\"failed\"}}\n\ndata: [DONE]\n\n", 502)]
    [InlineData(true, "data: [DONE]\n\n", 502)]
    [InlineData(true, "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"partial\"}}]}\n\n", 200)]
    public async Task FailedCompletionsDoNotChargeEvenWhenUpstreamSays200(bool stream, string raw, int status)
    {
        await using var dbf = new FileSqliteTestFactory();
        var config = await SeedGatewayAsync(dbf);
        var key = config.Snapshot.ApiKeys.Single();
        var settings = new AppSettingsService(dbf);
        var factory = new CountingHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(raw, Encoding.UTF8, stream ? "text/event-stream" : "application/json")
        });
        using (var usage = new UsageService(dbf, NullLogger<UsageService>.Instance, settings))
        {
            var billing = new BillingService(dbf, usage, config);
            var gw = new GatewayService(CreateOpenAiRegistry(factory), config, usage, settings,
                new WebSearchService(factory, settings, NullLogger<WebSearchService>.Instance), NullLogger<GatewayService>.Instance);
            var body = System.Text.Json.JsonSerializer.Serialize(new
            {
                model = "m", stream, messages = new[] { new { role = "user", content = "test" } }
            });
            var result = await InvokeOpenAiChatAsync(gw, config, billing, key, body, idempotencyKey: "err");
            Assert.Equal(status, result.StatusCode);
            Assert.DoesNotContain("[DONE]", result.Body);
            if (status == 200) Assert.Contains("error", result.Body);
        }
        await using var verify = dbf.CreateDbContext();
        Assert.Empty(await verify.CreditLedger.ToListAsync());
        Assert.Equal("failed", (await verify.IdempotencyRecords.SingleAsync()).Status);
        Assert.False((await verify.UsageLogs.SingleAsync()).Success);
    }

    [Fact]
    public async Task RejectedStreamEndsInErrorWithoutCompletionOrDebit()
    {
        await using var dbf = new FileSqliteTestFactory();
        var config = await SeedGatewayAsync(dbf);
        var key = config.Snapshot.ApiKeys.Single();
        var settings = new AppSettingsService(dbf);
        const string raw = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1000}}\n\ndata: [DONE]\n\n";
        var factory = new CountingHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(raw, Encoding.UTF8, "text/event-stream")
        });
        using var usage = new UsageService(dbf, NullLogger<UsageService>.Instance, settings);
        var billing = new BillingService(dbf, usage, config);
        var gw = new GatewayService(CreateOpenAiRegistry(factory), config, usage, settings,
            new WebSearchService(factory, settings, NullLogger<WebSearchService>.Instance), NullLogger<GatewayService>.Instance);
        const string body = "{\"model\":\"m\",\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"test\"}]}";
        var result = await InvokeOpenAiChatAsync(gw, config, billing, key, body, idempotencyKey: "over");
        Assert.Contains("insufficient_quota", result.Body);
        Assert.DoesNotContain("[DONE]", result.Body);
        await using var verify = dbf.CreateDbContext();
        Assert.Empty(await verify.CreditLedger.ToListAsync());
        Assert.Equal(0, (await verify.UsageLogs.SingleAsync()).Cost);
        Assert.Equal(0, (await verify.Users.SingleAsync()).TotalSpent);
    }

    [Fact]
    public async Task ZeroUsageAndFailedRetryLogCorrectly()
    {
        await using var dbf = new FileSqliteTestFactory();
        var config = await SeedGatewayAsync(dbf);
        var key = config.Snapshot.ApiKeys.Single();
        var settings = new AppSettingsService(dbf);
        var fail = true;
        const string reply = "{\"choices\":[{\"message\":{\"content\":\"hello\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":0,\"completion_tokens\":0,\"total_tokens\":0}}";
        var factory = new CountingHttpClientFactory(_ => new HttpResponseMessage(fail ? HttpStatusCode.BadRequest : HttpStatusCode.OK)
        {
            Content = new StringContent(fail ? "{\"error\":\"invalid\"}" : reply, Encoding.UTF8, "application/json")
        });
        using (var usage = new UsageService(dbf, NullLogger<UsageService>.Instance, settings))
        {
            var billing = new BillingService(dbf, usage, config);
            var gw = new GatewayService(CreateOpenAiRegistry(factory), config, usage, settings,
                new WebSearchService(factory, settings, NullLogger<WebSearchService>.Instance), NullLogger<GatewayService>.Instance);
            const string body = "{\"model\":\"m\",\"messages\":[{\"role\":\"user\",\"content\":\"test\"}]}";
            Assert.Equal(400, (await InvokeOpenAiChatAsync(gw, config, billing, key, body, "a", "retry")).StatusCode);
            fail = false;
            Assert.Equal(200, (await InvokeOpenAiChatAsync(gw, config, billing, key, body, "b", "retry")).StatusCode);
            Assert.Equal(200, (await InvokeOpenAiChatAsync(gw, config, billing, key, body, "c", "retry")).StatusCode);
        }
        Assert.Equal(2, factory.CallCount);
        await using var verify = dbf.CreateDbContext();
        var logs = await verify.UsageLogs.ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.Contains(logs, l => l.RequestId == "a" && !l.Success && l.Cost == 0);
        var paid = Assert.Single(logs, l => l.RequestId == "b" && l.Success && l.Cost > 0);
        Assert.Equal(-paid.Cost, (await verify.CreditLedger.SingleAsync()).AmountCents);
    }

    private static async Task<ConfigService> SeedGatewayAsync(IDbContextFactory<YuSwitch.Data.AppDbContext> dbf)
    {
        await using var db = dbf.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.Users.Add(new UserEntity { Id = 1, Email = "qa@example.invalid", Balance = BillingPrecision.ToAtomicCny(100m) });
        db.ApiKeys.Add(new ApiKeyEntity { Name = "k", KeyValue = "sk-test", UserId = 1 });
        db.Services.Add(new ServiceEntity { Id = 1, Name = "svc", ProviderType = "openai", ServerUrl = "https://example.invalid/v1" });
        db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "m", InputPricePer1M = 1_000_000, Currency = "CNY" });
        await db.SaveChangesAsync();
        var config = new ConfigService(dbf);
        await config.ReloadAsync();
        return config;
    }

    private static YuSwitch.Providers.ProviderRegistry CreateOpenAiRegistry(IHttpClientFactory factory)
    {
        var registry = new YuSwitch.Providers.ProviderRegistry(new ServiceCollection().BuildServiceProvider());
        registry.Register("openai", (svc, _) => new OpenAIProvider(factory.CreateClient("openai"), svc));
        registry.SetDefaultFactory((svc, _) => new OpenAIProvider(factory.CreateClient("openai"), svc));
        return registry;
    }

    private static DefaultHttpContext CreateHttpContext(string jsonBody, ApiKeyEntity key, string? xRequestId = null, string? idempotencyKey = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(jsonBody));
        ctx.Request.ContentType = "application/json";
        if (xRequestId is not null) ctx.Request.Headers["X-Request-Id"] = xRequestId;
        if (idempotencyKey is not null) ctx.Request.Headers["Idempotency-Key"] = idempotencyKey;
        ctx.Items["ApiKey"] = key.KeyValue;
        ctx.Items["ApiKeyEntity"] = key;
        ctx.Items["ApiKeyName"] = key.Name;
        ctx.Response.Body = new MemoryStream();
        ctx.RequestServices = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider();
        return ctx;
    }

    private static async Task<(int StatusCode, string Body)> InvokeOpenAiChatAsync(
        GatewayService gw, ConfigService config, BillingService billing, ApiKeyEntity key,
        string jsonBody, string? xRequestId = null, string? idempotencyKey = null)
    {
        var ctx = CreateHttpContext(jsonBody, key, xRequestId, idempotencyKey);
        var method = typeof(OpenAiEndpoints).GetMethod("HandleChatCompletion", BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = await (Task<IResult>)method.Invoke(null!, new object[] { ctx, gw, config, billing, CancellationToken.None })!;
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        using var sr = new StreamReader(ctx.Response.Body);
        return (ctx.Response.StatusCode, await sr.ReadToEndAsync());
    }

    private sealed class CountingHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responder) : IHttpClientFactory
    {
        private int _calls;
        public int CallCount => Volatile.Read(ref _calls);
        public HttpClient CreateClient(string name) => new(new LambdaHandler(req =>
        {
            Interlocked.Increment(ref _calls);
            return responder(req);
        }));
    }

    private sealed class LambdaHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static void SetSettingsCache(AppSettingsService settings, Dictionary<string, string> values)
    {
        typeof(AppSettingsService).GetField("_cache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(settings, values);
    }

    private sealed class StubHandler(string body, HttpMethod? expectedMethod = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(expectedMethod ?? HttpMethod.Post, request.Method);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream")
            });
        }
    }

    private sealed class ThrowingDbContextFactory : IDbContextFactory<YuSwitch.Data.AppDbContext>
    {
        public YuSwitch.Data.AppDbContext CreateDbContext() => throw new InvalidOperationException("DB not needed in this unit test");
        public Task<YuSwitch.Data.AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("DB not needed in this unit test");
    }

    private sealed class EmptyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler("{}"));
    }
}

file sealed class SqliteTestFactory : IDbContextFactory<YuSwitch.Data.AppDbContext>, IAsyncDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DbContextOptions<YuSwitch.Data.AppDbContext> _options;
    public SqliteTestFactory() { _connection.Open(); _options = new DbContextOptionsBuilder<YuSwitch.Data.AppDbContext>().UseSqlite(_connection).Options; }
    public YuSwitch.Data.AppDbContext CreateDbContext() => new(_options);
    public Task<YuSwitch.Data.AppDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(CreateDbContext());
    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}

file sealed class FileSqliteTestFactory : IDbContextFactory<YuSwitch.Data.AppDbContext>, IAsyncDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"yuswitch-test-{Guid.NewGuid():N}.db");
    private readonly DbContextOptions<YuSwitch.Data.AppDbContext> _options;
    public FileSqliteTestFactory()
    {
        _options = new DbContextOptionsBuilder<YuSwitch.Data.AppDbContext>().UseSqlite($"Data Source={_path}").Options;
    }
    public YuSwitch.Data.AppDbContext CreateDbContext() => new(_options);
    public Task<YuSwitch.Data.AppDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(CreateDbContext());
    public ValueTask DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (File.Exists(_path)) File.Delete(_path); } catch { }
        return ValueTask.CompletedTask;
    }
}




