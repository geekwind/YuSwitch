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
            var user = new UserEntity { Email = "billing@example.com", Username = "billing", PasswordHash = "x", Balance = 10, Status = "active" };
            var key = new ApiKeyEntity { Name = "user", KeyValue = "sk-user", UserId = 1 };
            db.Users.Add(user); await db.SaveChangesAsync(); key.UserId = user.Id; db.ApiKeys.Add(key);
            db.Services.Add(new ServiceEntity { Id = 1, Name = "svc", Enabled = true });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "test", Enabled = true, InputPricePer1M = 1_000_000 });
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
            var u = await db.Users.SingleAsync(); Assert.Equal(9, u.Balance); Assert.Single(await db.UsageLogs.ToListAsync());
        }
    }

    [Fact]
    public async Task BillingService_ConcurrentChargesOnlyOneWins()
    {
        await using var dbf = new SqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync()) { await db.Database.EnsureCreatedAsync(); db.Users.Add(new UserEntity { Email = "c@example.com", Username = "c", PasswordHash = "x", Balance = 3 }); await db.SaveChangesAsync(); var u = await db.Users.SingleAsync(); db.ApiKeys.Add(new ApiKeyEntity { Name = "c", KeyValue = "sk-c", UserId = u.Id }); db.Services.Add(new ServiceEntity { Id = 1, Name = "s" }); db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "m", InputPricePer1M = 1_000_000 }); await db.SaveChangesAsync(); }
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
            db.Users.Add(new UserEntity { Email = "dup@example.com", Username = "dup", PasswordHash = "x", Balance = 10 });
            await db.SaveChangesAsync();
            var user = await db.Users.SingleAsync();
            db.ApiKeys.Add(new ApiKeyEntity { Name = "dup", KeyValue = "sk-dup", UserId = user.Id });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "s" });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "m", InputPricePer1M = 1_000_000 });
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
        Assert.Single(await verify.UsageLogs.Where(x => x.RequestId == "same-request").ToListAsync());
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
        var task = (Task<IResult>)method.Invoke(null!, new object[] { ctx, gateway, chat, req, "open", (ApiKeyEntity?)null, new BillingService(dbf), config, "test-request", CancellationToken.None })!;
        var result = await task;
        await result.ExecuteAsync(ctx);
        Assert.Equal(404, ctx.Response.StatusCode);
        Assert.False(ctx.Response.HasStarted && ctx.Response.ContentType == "text/event-stream");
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




