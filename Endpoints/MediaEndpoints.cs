using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using YuSwitch.Data.Entities;
using YuSwitch.Gateway;
using YuSwitch.Models;
using YuSwitch.Providers.OpenAI;
using YuSwitch.Services;

namespace YuSwitch.Endpoints;

/// <summary>
/// Rerank (/v1/rerank, /v2/rerank, /rerank), Image (/v1/images/*), and
/// Audio (/v1/audio/*) endpoints with shared auth, idempotency, failover, and billing.
/// </summary>
public static class MediaEndpoints
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static IEndpointRouteBuilder MapMediaEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/rerank", (HttpContext ctx, GatewayService gw, ConfigService cfg, BillingService b, CancellationToken ct) =>
            HandleRerank(ctx, gw, cfg, b, "POST /rerank", ct)).RequireCors("Any");
        app.MapPost("/v1/rerank", (HttpContext ctx, GatewayService gw, ConfigService cfg, BillingService b, CancellationToken ct) =>
            HandleRerank(ctx, gw, cfg, b, "POST /v1/rerank", ct)).RequireCors("Any");
        app.MapPost("/v2/rerank", (HttpContext ctx, GatewayService gw, ConfigService cfg, BillingService b, CancellationToken ct) =>
            HandleRerank(ctx, gw, cfg, b, "POST /v2/rerank", ct)).RequireCors("Any");

        var img = app.MapGroup("/v1/images").RequireCors("Any");
        img.MapPost("/generations", HandleImageGenerate);
        img.MapPost("/edits", (HttpContext ctx, GatewayService gw, ConfigService cfg, BillingService b, CancellationToken ct) =>
            HandleImageMultipart(ctx, gw, cfg, b, "edits", ct));
        img.MapPost("/variations", (HttpContext ctx, GatewayService gw, ConfigService cfg, BillingService b, CancellationToken ct) =>
            HandleImageMultipart(ctx, gw, cfg, b, "variations", ct));

        var aud = app.MapGroup("/v1/audio").RequireCors("Any");
        aud.MapPost("/speech", HandleAudioSpeech);
        aud.MapPost("/transcriptions", (HttpContext ctx, GatewayService gw, ConfigService cfg, BillingService b, CancellationToken ct) =>
            HandleAudioMultipart(ctx, gw, cfg, b, "transcriptions", ct));
        aud.MapPost("/translations", (HttpContext ctx, GatewayService gw, ConfigService cfg, BillingService b, CancellationToken ct) =>
            HandleAudioMultipart(ctx, gw, cfg, b, "translations", ct));

        return app;
    }

    private static async Task<IResult> HandleRerank(
        HttpContext ctx, GatewayService gw, ConfigService config, BillingService billing, string endpointTag, CancellationToken ct)
    {
        var (rawBody, root, err) = await ParseJsonBodyAsync(ctx, ct);
        if (err is not null) return err;

        var model = ReadString(root, "model");
        if (model.Length == 0) return Error(400, "model is required", "invalid_request_error");
        var query = ReadString(root, "query");
        var docCount = root.TryGetProperty("documents", out var docsEl) && docsEl.ValueKind == JsonValueKind.Array
            ? docsEl.GetArrayLength() : 0;
        var approxText = new StringBuilder(query);
        if (docsEl.ValueKind == JsonValueKind.Array)
            foreach (var d in docsEl.EnumerateArray())
                approxText.Append('\n').Append(d.ValueKind == JsonValueKind.String ? d.GetString() : d.GetRawText());

        var gate = await PrepareBillingAsync(ctx, config, billing, model, endpointTag, rawBody, ct);
        if (gate.EarlyResult is not null) return gate.EarlyResult;

        var mediaCtx = BuildMediaCtx(ctx, gate.Key, gate.Idem, model, $"[rerank ×{docCount}] {query}");
        try
        {
            var res = await gw.RerankAsync(rawBody, mediaCtx, gate.ApiKeyName, ct);
            var bodyStr = Encoding.UTF8.GetString(res.Body);
            if (gate.Key?.UserId is not null)
            {
                var tokens = res.TotalTokens > 0 ? res.TotalTokens : Math.Max(1, approxText.Length / 4);
                var usage = new Usage
                {
                    PromptTokens = res.PromptTokens > 0 ? res.PromptTokens : tokens,
                    TotalTokens = tokens,
                };
                var chargeErr = await FinalizeChargeAsync(billing, gate.Key, model, usage, config, gate.Idem, bodyStr, "application/json", mediaCtx.LastUsageLog);
                if (chargeErr is not null) return chargeErr;
            }
            return Results.Bytes(res.Body, "application/json");
        }
        catch (Exception ex) { return await HandleErrorAsync(ex, billing, gate.Key, gate.Idem, "rerank requires a model flagged 支持Rerank"); }
    }

    private static async Task<IResult> HandleImageGenerate(
        HttpContext ctx, GatewayService gw, ConfigService config, BillingService billing, CancellationToken ct)
    {
        var (rawBody, root, err) = await ParseJsonBodyAsync(ctx, ct);
        if (err is not null) return err;

        var model = ReadString(root, "model");
        if (model.Length == 0) model = "dall-e-3";
        var prompt = ReadString(root, "prompt");
        if (prompt.Length == 0) return Error(400, "prompt is required", "invalid_request_error");
        var reqN = root.TryGetProperty("n", out var nEl) && nEl.TryGetInt32(out var nv) && nv > 0 ? nv : 1;

        var gate = await PrepareBillingAsync(ctx, config, billing, model, "POST /v1/images/generations", rawBody, ct);
        if (gate.EarlyResult is not null) return gate.EarlyResult;

        var mediaCtx = BuildMediaCtx(ctx, gate.Key, gate.Idem, model, $"[image ×{reqN}] {prompt}");
        try
        {
            var res = await gw.GenerateImageAsync(rawBody, mediaCtx, gate.ApiKeyName, ct);
            var bodyStr = Encoding.UTF8.GetString(res.Body);
            if (gate.Key?.UserId is not null)
            {
                var usage = res.Usage ?? new Usage { PromptTokens = Math.Max(1, prompt.Length / 4) };
                usage.ImageCount = Math.Max(1, res.ImageCount > 0 ? res.ImageCount : reqN);
                var chargeErr = await FinalizeChargeAsync(billing, gate.Key, model, usage, config, gate.Idem, bodyStr, "application/json", mediaCtx.LastUsageLog);
                if (chargeErr is not null) return chargeErr;
            }
            return Results.Bytes(res.Body, "application/json");
        }
        catch (Exception ex) { return await HandleErrorAsync(ex, billing, gate.Key, gate.Idem, "images requires a model flagged 支持ImageGen"); }
    }

    private static async Task<IResult> HandleImageMultipart(
        HttpContext ctx, GatewayService gw, ConfigService config, BillingService billing, string subPath, CancellationToken ct)
    {
        if (!ctx.Request.HasFormContentType)
            return Error(400, "multipart/form-data Content-Type is required", "invalid_request_error");

        MultipartRelayPayload form;
        try { form = await MultipartRelayPayload.ReadFromRequestAsync(ctx.Request, ct); }
        catch (Exception ex) { return Error(400, $"invalid multipart body: {ex.Message}", "invalid_request_error"); }

        if (form.Files.Count == 0)
            return Error(400, "image file is required", "invalid_request_error");

        var model = form.GetFirstField("model");
        if (string.IsNullOrEmpty(model)) model = "dall-e-2";
        var prompt = form.GetFirstField("prompt");
        var reqN = int.TryParse(form.GetFirstField("n"), out var nv) && nv > 0 ? nv : 1;
        var hashInput = HashMultipart(form);

        var gate = await PrepareBillingAsync(ctx, config, billing, model, $"POST /v1/images/{subPath}", hashInput, ct);
        if (gate.EarlyResult is not null) return gate.EarlyResult;

        var mediaCtx = BuildMediaCtx(ctx, gate.Key, gate.Idem, model, $"[image-{subPath} ×{reqN}] {prompt}");
        try
        {
            var res = await gw.MultipartImageAsync(subPath, form, mediaCtx, gate.ApiKeyName, ct);
            var bodyStr = Encoding.UTF8.GetString(res.Body);
            if (gate.Key?.UserId is not null)
            {
                var usage = res.Usage ?? new Usage { PromptTokens = Math.Max(0, prompt.Length / 4) };
                usage.ImageCount = Math.Max(1, res.ImageCount > 0 ? res.ImageCount : reqN);
                var chargeErr = await FinalizeChargeAsync(billing, gate.Key, model, usage, config, gate.Idem, bodyStr, "application/json", mediaCtx.LastUsageLog);
                if (chargeErr is not null) return chargeErr;
            }
            return Results.Bytes(res.Body, "application/json");
        }
        catch (Exception ex) { return await HandleErrorAsync(ex, billing, gate.Key, gate.Idem, "images requires a model flagged 支持ImageGen"); }
    }

    private static async Task<IResult> HandleAudioSpeech(
        HttpContext ctx, GatewayService gw, ConfigService config, BillingService billing, CancellationToken ct)
    {
        var (rawBody, root, err) = await ParseJsonBodyAsync(ctx, ct);
        if (err is not null) return err;

        var model = ReadString(root, "model");
        if (model.Length == 0) model = "tts-1";
        var input = ReadString(root, "input");
        if (input.Length == 0) return Error(400, "input text is required", "invalid_request_error");

        var gate = await PrepareBillingAsync(ctx, config, billing, model, "POST /v1/audio/speech", rawBody, ct);
        if (gate.EarlyResult is not null) return gate.EarlyResult;

        var mediaCtx = BuildMediaCtx(ctx, gate.Key, gate.Idem, model, $"[tts {input.Length} chars] {input}");
        try
        {
            var res = await gw.SpeechAsync(rawBody, mediaCtx, gate.ApiKeyName, ct);
            if (gate.Key?.UserId is not null)
            {
                var usage = res.Usage ?? new Usage { PromptTokens = Math.Max(1, input.Length / 4) };
                usage.CharCount = input.Length;
                // Do not cache raw binary MP3 bytes into IdempotencyRecords.ResponseBody text column.
                var charge = await billing.ChargeAsync(
                    gate.Key, model, usage, config,
                    gate.Idem.BillingId, gate.Idem.RequestHash, gate.Idem.TraceRequestId, true,
                    null, res.ContentType, 200, mediaCtx.LastUsageLog, CancellationToken.None);
                if (!charge.Charged && charge.Status == "conflict")
                    return Error(409, "idempotency key already used with different request content", "idempotency_conflict");
                if (!charge.Charged && charge.Status == "insufficient_balance")
                    return Error(402, "insufficient balance", "insufficient_quota");
            }
            return Results.Bytes(res.Bytes, res.ContentType);
        }
        catch (Exception ex) { return await HandleErrorAsync(ex, billing, gate.Key, gate.Idem, "audio requires a model flagged 支持Audio"); }
    }

    private static async Task<IResult> HandleAudioMultipart(
        HttpContext ctx, GatewayService gw, ConfigService config, BillingService billing, string subPath, CancellationToken ct)
    {
        if (!ctx.Request.HasFormContentType)
            return Error(400, "multipart/form-data Content-Type is required", "invalid_request_error");

        MultipartRelayPayload form;
        try { form = await MultipartRelayPayload.ReadFromRequestAsync(ctx.Request, ct); }
        catch (Exception ex) { return Error(400, $"invalid multipart body: {ex.Message}", "invalid_request_error"); }

        if (form.Files.Count == 0)
            return Error(400, "audio file is required", "invalid_request_error");

        var model = form.GetFirstField("model");
        if (string.IsNullOrEmpty(model)) model = "whisper-1";
        var hashInput = HashMultipart(form);

        var gate = await PrepareBillingAsync(ctx, config, billing, model, $"POST /v1/audio/{subPath}", hashInput, ct);
        if (gate.EarlyResult is not null) return gate.EarlyResult;

        var totalBytes = form.Files.Sum(f => (long)f.Data.Length);
        var mediaCtx = BuildMediaCtx(ctx, gate.Key, gate.Idem, model, $"[audio-{subPath} {totalBytes}B]");
        try
        {
            var res = await gw.TranscribeOrTranslateAsync(subPath, form, mediaCtx, gate.ApiKeyName, ct);
            var bodyStr = Encoding.UTF8.GetString(res.Body);
            if (gate.Key?.UserId is not null)
            {
                // If upstream didn't report duration (e.g. response_format=json vs verbose_json),
                // estimate conservatively (~16 KB/s MP3/WAV floor, min 1s) so billing never skips.
                var estSeconds = res.DurationSeconds is { } d && d > 0
                    ? d
                    : Math.Max(1m, decimal.Round(totalBytes / 16_000m, 2));
                var usage = res.Usage ?? new Usage { PromptTokens = Math.Max(1, bodyStr.Length / 4) };
                usage.AudioSeconds = estSeconds;
                var chargeErr = await FinalizeChargeAsync(billing, gate.Key, model, usage, config, gate.Idem, bodyStr, res.ContentType, mediaCtx.LastUsageLog);
                if (chargeErr is not null) return chargeErr;
            }
            return Results.Bytes(res.Body, res.ContentType);
        }
        catch (Exception ex) { return await HandleErrorAsync(ex, billing, gate.Key, gate.Idem, "audio requires a model flagged 支持Audio"); }
    }

    // --- Shared helpers ---

    private sealed record GateResult(
        IResult? EarlyResult,
        ApiKeyEntity? Key,
        string ApiKeyName,
        BillingService.IdempotencyContext Idem);

    private static async Task<GateResult> PrepareBillingAsync(
        HttpContext ctx, ConfigService config, BillingService billing,
        string model, string endpointTag, byte[] bodyBytes, CancellationToken ct)
    {
        if (!CheckModelPermission(ctx, config, model))
            return new GateResult(Error(403, "model not allowed for this api key", "invalid_request_error"), null, "", default);

        var apiKeyName = ctx.Items["ApiKeyName"] as string ?? "";
        var key = ctx.Items["ApiKeyEntity"] as ApiKeyEntity;
        var preflight = await billing.PreflightAsync(key, ct);
        if (!preflight.Allowed)
            return new GateResult(Error(402, preflight.Error ?? "insufficient balance", "insufficient_quota"), key, apiKeyName, default);

        var idem = BillingService.CreateContext(ctx.Request, endpointTag, bodyBytes);
        ctx.Response.Headers["X-Request-Id"] = idem.TraceRequestId;
        var decision = await billing.BeginRequestAsync(
            key, idem.BillingId, idem.IsClientIdempotencyKey, idem.RequestHash, idem.TraceRequestId, ct);
        if (decision.Kind == "conflict")
            return new GateResult(Error(409, decision.ErrorMessage ?? "idempotency conflict", "idempotency_conflict"), key, apiKeyName, idem);
        if (decision.Kind == "replay")
            return new GateResult(new StatusTextResult(decision.ReplayBody!, decision.ReplayContentType ?? "application/json", decision.ReplayStatusCode ?? 200), key, apiKeyName, idem);

        return new GateResult(null, key, apiKeyName, idem);
    }

    private static async Task<IResult?> FinalizeChargeAsync(
        BillingService billing, ApiKeyEntity key, string model, Usage usage,
        ConfigService config, BillingService.IdempotencyContext idem,
        string responseBody, string contentType, UsageLogEntity? telemetry)
    {
        var charge = await billing.ChargeAsync(
            key, model, usage, config,
            idem.BillingId, idem.RequestHash, idem.TraceRequestId, true,
            responseBody, contentType, 200, telemetry, CancellationToken.None);
        if (!charge.Charged && charge.Status == "conflict")
            return Error(409, "idempotency key already used with different request content", "idempotency_conflict");
        if (!charge.Charged && charge.Status == "insufficient_balance")
            return Error(402, "insufficient balance", "insufficient_quota");
        return null;
    }

    private static async Task<IResult> HandleErrorAsync(
        Exception ex, BillingService billing, ApiKeyEntity? key, BillingService.IdempotencyContext idem, string notFoundHint)
    {
        await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
        return ex switch
        {
            ModelNotFoundException => Error(404, $"{ex.Message} ({notFoundHint})", "invalid_request_error"),
            ServiceCapacityException => Error(503, ex.Message, "server_error"),
            UpstreamException ue => new StatusTextResult(ue.UpstreamBody, "application/json", (int)ue.StatusCode),
            _ => Error(500, ex.Message, "server_error"),
        };
    }

    private static GatewayMediaContext BuildMediaCtx(
        HttpContext ctx, ApiKeyEntity? key, BillingService.IdempotencyContext idem, string model, string preview)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in new[] { "user-agent", "x-client-request-id", "accept-language" })
        {
            var v = ctx.Request.Headers[k].ToString();
            if (!string.IsNullOrEmpty(v)) headers[k] = v;
        }
        return new GatewayMediaContext
        {
            ClientModel = model,
            TraceRequestId = idem.TraceRequestId,
            BillingId = idem.BillingId,
            BillingRequestHash = idem.RequestHash,
            BillingUserId = key?.UserId,
            BillingApiKeyId = key?.Id,
            BillingGroupId = key?.GroupId,
            ExtraHeaders = headers,
            PromptPreview = preview,
        };
    }

    private static async Task<(byte[] Raw, JsonElement Root, IResult? Error)> ParseJsonBodyAsync(HttpContext ctx, CancellationToken ct)
    {
        await using var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms, ct);
        var raw = ms.ToArray();
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return (raw, doc.RootElement.Clone(), null);
        }
        catch (JsonException ex)
        {
            return (raw, default, Error(400, $"invalid request body: {ex.Message}", "invalid_request_error"));
        }
    }

    private static byte[] HashMultipart(MultipartRelayPayload form)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var kv in form.Fields.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            sha.AppendData(Encoding.UTF8.GetBytes(kv.Key + "="));
            foreach (var v in kv.Value) sha.AppendData(Encoding.UTF8.GetBytes(v + "\n"));
        }
        foreach (var f in form.Files)
        {
            sha.AppendData(Encoding.UTF8.GetBytes($"{f.FieldName}:{f.FileName}:{f.Data.Length}:"));
            sha.AppendData(f.Data);
        }
        return sha.GetHashAndReset();
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";

    private static bool CheckModelPermission(HttpContext ctx, ConfigService config, string model)
    {
        var snap = config.Snapshot;
        if (snap.ApiKeys.Count == 0) return true;
        var keyValue = ctx.Items["ApiKey"] as string;
        var key = snap.ApiKeys.FirstOrDefault(k => k.KeyValue == keyValue);
        return key?.AllowsModel(model) ?? false;
    }

    private static IResult Error(int status, string message, string type) =>
        Results.Json(new ErrorResponse
        {
            Error = new ErrorDetail { Message = message, Type = type, Code = type },
        }, JsonOpts, statusCode: status);
}
