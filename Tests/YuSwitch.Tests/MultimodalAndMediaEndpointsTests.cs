using System.Net;
using System.Net.Http.Headers;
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

public class MultimodalAndMediaEndpointsTests
{
    [Fact]
    public async Task Embeddings_SupportsTokenArraysDimensionsUserAndVerbatimResponse()
    {
        await using var dbf = new MediaSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var user = new UserEntity { Email = "emb@example.com", Username = "emb", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(100m), Status = "active" };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            db.ApiKeys.Add(new ApiKeyEntity { Name = "k", KeyValue = "sk-emb", UserId = user.Id, Enabled = true });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "emb-svc", ProviderType = "openai", ServerUrl = "https://emb.test/v1", Enabled = true, CredentialsJson = "{\"api_key\":\"k\"}" });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "emb-alias", UpstreamModel = "text-embedding-3-small", SupportsEmbeddings = true, Currency = "CNY", InputPricePer1M = 1_000_000m, Enabled = true });
            await db.SaveChangesAsync();
        }

        string? capturedReqBody = null;
        const string upstreamResp = "{\"object\":\"list\",\"data\":[{\"object\":\"embedding\",\"index\":0,\"embedding\":[0.1234567890123]}],\"model\":\"text-embedding-3-small\",\"usage\":{\"prompt_tokens\":5,\"total_tokens\":5}}";
        var handler = new MediaStubHandler(req =>
        {
            capturedReqBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(upstreamResp, Encoding.UTF8, "application/json") };
        });

        var (gw, config, billing, key, usageSvc) = CreateEnv(dbf, handler);
        using var _ = usageSvc;

        var body = "{\"model\":\"emb-alias\",\"input\":[[11,22,33],[44,55]],\"dimensions\":256,\"encoding_format\":\"float\",\"user\":\"end-user-1\"}";
        var ctx = CreateJsonCtx(body, key);
        var embMethod = typeof(OpenAiEndpoints).GetMethod("HandleEmbeddings", BindingFlags.NonPublic | BindingFlags.Static)!;
        await (await (Task<IResult>)embMethod.Invoke(null!, new object[] { ctx, gw, config, billing, CancellationToken.None })!).ExecuteAsync(ctx);

        Assert.Equal(200, ctx.Response.StatusCode);
        Assert.NotNull(capturedReqBody);
        using var sent = JsonDocument.Parse(capturedReqBody!);
        Assert.Equal("text-embedding-3-small", sent.RootElement.GetProperty("model").GetString());
        Assert.Equal(256, sent.RootElement.GetProperty("dimensions").GetInt32());
        Assert.Equal("float", sent.RootElement.GetProperty("encoding_format").GetString());
        Assert.Equal("end-user-1", sent.RootElement.GetProperty("user").GetString());

        ctx.Response.Body.Position = 0;
        var outStr = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        // Raw float precision preserved, model rewritten back to client alias, no spurious completion_tokens:0
        Assert.Contains("0.1234567890123", outStr);
        Assert.Contains("\"model\":\"emb-alias\"", outStr);
        Assert.DoesNotContain("completion_tokens", outStr);

        await using var verify = await dbf.CreateDbContextAsync();
        Assert.Equal(BillingPrecision.ToAtomicCny(95m), (await verify.Users.SingleAsync()).Balance);
    }

    [Fact]
    public async Task VisionCapabilityFlag_EnforcesSupportsVisionAndAutoDetectsOnDiscover()
    {
        await using var dbf = new MediaSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            db.Services.Add(new ServiceEntity { Id = 1, Name = "vis-svc", ProviderType = "openai", ServerUrl = "https://vis.test/v1", Enabled = true, CredentialsJson = "{\"api_key\":\"k\"}" });
            db.Models.Add(new ModelEntity { ServiceId = 1, ModelName = "text-only", SupportsVision = false, Enabled = true });
            await db.SaveChangesAsync();
        }
        var handler = new MediaStubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":\"1\",\"object\":\"chat.completion\",\"model\":\"text-only\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}", Encoding.UTF8, "application/json")
        });
        var (gw, config, _, _, usageSvc) = CreateEnv(dbf, handler);
        using var _ = usageSvc;

        var imgReq = new ChatRequest
        {
            Model = "text-only",
            Messages = new()
            {
                new ChatMessage
                {
                    Role = "user",
                    Parts = new() { new ContentPart { Type = "image_url", ImageUrl = new ImageUrl { Url = "https://example.com/a.png" } } },
                }
            }
        };
        await Assert.ThrowsAsync<ModelNotFoundException>(() => gw.ChatAsync(imgReq, "open", CancellationToken.None));

        // Verify capability inference on common model names
        Assert.True(AdminEndpoints.InferModelCapabilities("gpt-4o").Vision);
        Assert.True(AdminEndpoints.InferModelCapabilities("bge-reranker-v2-m3").Rerank);
        Assert.True(AdminEndpoints.InferModelCapabilities("text-embedding-3-small").Embeddings);
        Assert.True(AdminEndpoints.InferModelCapabilities("dall-e-3").ImageGen);
        Assert.True(AdminEndpoints.InferModelCapabilities("tts-1").Audio);
    }

    [Fact]
    public async Task RerankImageAndAudioEndpoints_RouteHandleMultipartAndBillUnitPrices()
    {
        await using var dbf = new MediaSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            var user = new UserEntity { Email = "media@example.com", Username = "m", PasswordHash = "x", Balance = BillingPrecision.ToAtomicCny(100m), Status = "active" };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            db.ApiKeys.Add(new ApiKeyEntity { Name = "k-m", KeyValue = "sk-m", UserId = user.Id, Enabled = true });
            db.Services.Add(new ServiceEntity { Id = 1, Name = "omni", ProviderType = "openai", ServerUrl = "https://omni.test/v1", Enabled = true, CredentialsJson = "{\"api_key\":\"k\"}" });
            db.Models.AddRange(
                new ModelEntity { ServiceId = 1, ModelName = "bge-reranker", SupportsRerank = true, Currency = "CNY", InputPricePer1M = 1_000_000m, Enabled = true },
                new ModelEntity { ServiceId = 1, ModelName = "dall-e-3", SupportsImageGen = true, Currency = "CNY", PricePerImage = 2.5m, Enabled = true },
                new ModelEntity { ServiceId = 1, ModelName = "tts-1", SupportsAudio = true, Currency = "CNY", PricePer1MChars = 1_000_000m, Enabled = true },
                new ModelEntity { ServiceId = 1, ModelName = "whisper-1", SupportsAudio = true, Currency = "CNY", PricePerAudioMinute = 6.0m, Enabled = true });
            await db.SaveChangesAsync();
        }

        var hitUrls = new List<string>();
        var handler = new MediaStubHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            hitUrls.Add(url);
            if (url.EndsWith("/rerank"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"r1\",\"results\":[{\"index\":0,\"relevance_score\":0.99}],\"usage\":{\"total_tokens\":2}}", Encoding.UTF8, "application/json") };
            if (url.Contains("/images/"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"created\":1,\"data\":[{\"url\":\"https://img/1.png\"},{\"url\":\"https://img/2.png\"}]}", Encoding.UTF8, "application/json") };
            if (url.EndsWith("/audio/speech"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 0x49, 0x44, 0x33 }) { Headers = { ContentType = new MediaTypeHeaderValue("audio/mpeg") } } };
            // /audio/transcriptions (duration = 30s -> 0.5 min * 6.0 = 3 CNY)
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"text\":\"hello world\",\"duration\":30.0}", Encoding.UTF8, "application/json") };
        });

        var (gw, config, billing, key, usageSvc) = CreateEnv(dbf, handler);
        using var _ = usageSvc;

        // 1. Rerank -> 2 tokens * 1 CNY/tok = 2 CNY
        var rerankMethod = typeof(MediaEndpoints).GetMethod("HandleRerank", BindingFlags.NonPublic | BindingFlags.Static)!;
        var rCtx = CreateJsonCtx("{\"model\":\"bge-reranker\",\"query\":\"hi\",\"documents\":[\"doc1\"]}", key);
        await (await (Task<IResult>)rerankMethod.Invoke(null!, new object[] { rCtx, gw, config, billing, "POST /v1/rerank", CancellationToken.None })!).ExecuteAsync(rCtx);
        Assert.Equal(200, rCtx.Response.StatusCode);

        // 2. Image Generation (2 images * 2.5 CNY = 5 CNY) + Image Edit multipart (2 images * 2.5 CNY = 5 CNY)
        var imgGenMethod = typeof(MediaEndpoints).GetMethod("HandleImageGenerate", BindingFlags.NonPublic | BindingFlags.Static)!;
        var igCtx = CreateJsonCtx("{\"model\":\"dall-e-3\",\"prompt\":\"a cat\",\"n\":2}", key);
        await (await (Task<IResult>)imgGenMethod.Invoke(null!, new object[] { igCtx, gw, config, billing, CancellationToken.None })!).ExecuteAsync(igCtx);
        Assert.Equal(200, igCtx.Response.StatusCode);

        var imgMpMethod = typeof(MediaEndpoints).GetMethod("HandleImageMultipart", BindingFlags.NonPublic | BindingFlags.Static)!;
        var ieCtx = CreateMultipartCtx("dall-e-3", "image", "a.png", "image/png", new byte[] { 1, 2, 3, 4 }, key);
        await (await (Task<IResult>)imgMpMethod.Invoke(null!, new object[] { ieCtx, gw, config, billing, "edits", CancellationToken.None })!).ExecuteAsync(ieCtx);
        Assert.Equal(200, ieCtx.Response.StatusCode);

        // 3. Audio Speech ("abcd" = 4 chars * 1 CNY/char = 4 CNY) + Audio Transcription (30s = 0.5 min * 6 CNY = 3 CNY)
        var ttsMethod = typeof(MediaEndpoints).GetMethod("HandleAudioSpeech", BindingFlags.NonPublic | BindingFlags.Static)!;
        var tCtx = CreateJsonCtx("{\"model\":\"tts-1\",\"input\":\"abcd\",\"voice\":\"alloy\"}", key);
        await (await (Task<IResult>)ttsMethod.Invoke(null!, new object[] { tCtx, gw, config, billing, CancellationToken.None })!).ExecuteAsync(tCtx);
        Assert.Equal(200, tCtx.Response.StatusCode);
        Assert.Equal("audio/mpeg", tCtx.Response.ContentType);

        var asrMethod = typeof(MediaEndpoints).GetMethod("HandleAudioMultipart", BindingFlags.NonPublic | BindingFlags.Static)!;
        var aCtx = CreateMultipartCtx("whisper-1", "file", "a.wav", "audio/wav", new byte[] { 5, 6, 7, 8 }, key);
        await (await (Task<IResult>)asrMethod.Invoke(null!, new object[] { aCtx, gw, config, billing, "transcriptions", CancellationToken.None })!).ExecuteAsync(aCtx);
        Assert.Equal(200, aCtx.Response.StatusCode);

        // Total charged: 2 + 5 + 5 + 4 + 3 = 19 CNY -> remaining 81 CNY
        await using var verify = await dbf.CreateDbContextAsync();
        Assert.Equal(BillingPrecision.ToAtomicCny(81m), (await verify.Users.SingleAsync()).Balance);
        Assert.Equal(5, hitUrls.Count);
    }

    [Fact]
    public async Task LiteLlmImport_ImportsImageCharacterAndAudioUnitPrices()
    {
        await using var dbf = new MediaSqliteTestFactory();
        await using (var db = await dbf.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();

        var json = """
        {
          "dall-e-3": { "mode": "image_generation", "input_cost_per_image": 0.04 },
          "tts-1": { "mode": "audio_speech", "input_cost_per_character": 0.000015 },
          "whisper-1": { "mode": "audio_transcription", "input_cost_per_audio_per_second": 0.0001 }
        }
        """;
        var res = await PricingCatalogService.ImportLiteLlmJsonAsync(dbf, json, overwriteExisting: true);
        Assert.Equal(3, res.Added);

        await using var verify = await dbf.CreateDbContextAsync();
        Assert.Equal(0.04m, (await verify.ModelCatalog.SingleAsync(x => x.ModelName == "dall-e-3")).PricePerImage);
        Assert.Equal(15.0m, (await verify.ModelCatalog.SingleAsync(x => x.ModelName == "tts-1")).PricePer1MChars);
        Assert.Equal(0.006m, (await verify.ModelCatalog.SingleAsync(x => x.ModelName == "whisper-1")).PricePerAudioMinute);
    }

    private static (GatewayService gw, ConfigService config, BillingService billing, ApiKeyEntity key, UsageService usage) CreateEnv(
        IDbContextFactory<AppDbContext> dbf, HttpMessageHandler handler)
    {
        var config = new ConfigService(dbf);
        config.ReloadAsync().GetAwaiter().GetResult();
        var settings = new AppSettingsService(dbf);
        var billing = new BillingService(dbf, config: config, settings: settings);
        var key = config.Snapshot.ApiKeys.FirstOrDefault() ?? new ApiKeyEntity();
        var sp = new ServiceCollection().BuildServiceProvider();
        var registry = new ProviderRegistry(sp);
        registry.Register("openai", (svc, _) => new OpenAIProvider(new HttpClient(handler), svc));
        var usage = new UsageService(dbf, NullLogger<UsageService>.Instance, settings);
        var gw = new GatewayService(registry, config, usage, settings,
            new WebSearchService(new MediaHttpClientFactory(handler), settings, NullLogger<WebSearchService>.Instance),
            NullLogger<GatewayService>.Instance);
        return (gw, config, billing, key, usage);
    }

    private static DefaultHttpContext CreateJsonCtx(string json, ApiKeyEntity key)
    {
        var ctx = new DefaultHttpContext
        {
            Request = { Method = "POST", ContentType = "application/json", Body = new MemoryStream(Encoding.UTF8.GetBytes(json)) },
            Response = { Body = new MemoryStream() },
            RequestServices = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider(),
        };
        ctx.Items["ApiKey"] = key.KeyValue;
        ctx.Items["ApiKeyEntity"] = key;
        ctx.Items["ApiKeyName"] = key.Name;
        return ctx;
    }

    private static DefaultHttpContext CreateMultipartCtx(
        string model, string fileField, string fileName, string contentType, byte[] data, ApiKeyEntity key)
    {
        var boundary = "----yuswitchtest";
        using var mp = new MultipartFormDataContent(boundary);
        mp.Add(new StringContent(model), "model");
        var fc = new ByteArrayContent(data);
        fc.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        mp.Add(fc, fileField, fileName);
        var ms = new MemoryStream();
        mp.CopyToAsync(ms).GetAwaiter().GetResult();
        ms.Position = 0;

        var ctx = new DefaultHttpContext
        {
            Request = { Method = "POST", ContentType = $"multipart/form-data; boundary={boundary}", Body = ms },
            Response = { Body = new MemoryStream() },
            RequestServices = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider(),
        };
        ctx.Items["ApiKey"] = key.KeyValue;
        ctx.Items["ApiKeyEntity"] = key;
        ctx.Items["ApiKeyName"] = key.Name;
        return ctx;
    }
}

file sealed class MediaSqliteTestFactory : IDbContextFactory<AppDbContext>, IAsyncDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DbContextOptions<AppDbContext> _options;
    public MediaSqliteTestFactory()
    {
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
    }
    public AppDbContext CreateDbContext() => new(_options);
    public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(CreateDbContext());
    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}

file sealed class MediaStubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(responder(request));
}

file sealed class MediaHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}
