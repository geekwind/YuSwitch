using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using YuSwitch.Data.Entities;
using YuSwitch.Gateway;
using YuSwitch.Models;
using YuSwitch.Providers.OpenAI;
using YuSwitch.Services;

namespace YuSwitch.Endpoints;

/// <summary>
/// OpenAI-compatible inbound endpoints: /v1/chat/completions,
/// /v1/models, /v1/embeddings. This is the primary client-facing surface.
/// </summary>
public static class OpenAiEndpoints
{
    public static IEndpointRouteBuilder MapOpenAiEndpoints(this IEndpointRouteBuilder app)
    {
        // The permissive "Any" CORS policy applies ONLY to this gateway data
        // plane (browser client apps call it cross-origin). The admin surface
        // deliberately gets no CORS headers (see Program.cs).
        var g = app.MapGroup("/v1").RequireCors("Any");

        g.MapPost("/chat/completions", HandleChatCompletion);

        g.MapGet("/models", HandleListModels);
        g.MapGet("/models/{model}", HandleGetModel);
        g.MapGet("/connectivity", HandleConnectivity);
        g.MapPost("/connectivity", HandleConnectivityPost);
        g.MapPost("/embeddings", HandleEmbeddings);

        return app;
    }

    private static async Task<IResult> HandleChatCompletion(
        HttpContext ctx, GatewayService gw, ConfigService config, BillingService billing, CancellationToken ct)
    {
        // Read the raw body once: keep the bytes so the provider can forward
        // them verbatim (or patch the model field) instead of re-serializing
        // the typed ChatRequest — the fast path that avoids unknown-field loss
        // and extra JSON passes on the hot path.
        var rawBody = await ReadBodyAsync(ctx.Request.Body, ct);
        ChatRequest req;
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            req = doc.RootElement.Deserialize<ChatRequest>(JsonOpts) ?? new ChatRequest();
        }
        catch (JsonException ex)
        {
            // Malformed request body must come back as the OpenAI error envelope
            // (400), not as an unhandled 500 from the exception middleware.
            return Error(400, $"invalid request body: {ex.Message}", "invalid_request_error");
        }
        req.OriginalPayload = rawBody;
        req.ClientModel = req.Model;
        // Sticky session engages ONLY on an explicit X-Session-Id header — a
        // client's `user` field no longer pins affinity (it defeated load
        // balancing because most SDKs send a stable user id).
        req.SessionId = ctx.Request.Headers["X-Session-Id"].FirstOrDefault();
        // Forward client headers that upstreams need (anthropic-version, beta, etc.)
        req.ExtraHeaders = ExtractForwardableHeaders(ctx.Request.Headers);
        var apiKeyName = ctx.Items["ApiKeyName"] as string ?? "";
        var key = ctx.Items["ApiKeyEntity"] as ApiKeyEntity;

        if (!CheckModelPermission(ctx, config, req.Model))
            return Error(403, "model not allowed for this api key", "invalid_request_error");
        var idem = BillingService.CreateContext(ctx.Request, "POST /v1/chat/completions", rawBody);
        ctx.Response.Headers["X-Request-Id"] = idem.TraceRequestId;
        var decision = await billing.PrepareRequestAsync(key, idem, ct);
        if (decision.Kind == "denied")
            return Error(402, decision.ErrorMessage ?? "insufficient balance", "insufficient_quota");
        if (decision.Kind == "conflict")
            return Error(409, decision.ErrorMessage ?? "idempotency conflict", "idempotency_conflict");
        if (decision.Kind == "replay")
            return new StatusTextResult(decision.ReplayBody!, decision.ReplayContentType ?? "application/json", decision.ReplayStatusCode ?? 200);

        req.TraceRequestId = idem.TraceRequestId;
        req.BillingId = idem.BillingId;
        req.BillingRequestHash = idem.RequestHash;
        req.BillingUserId = key?.UserId;
        req.BillingApiKeyId = key?.Id;
        req.BillingGroupId = key?.GroupId;

        if (req.Stream)
            return await StreamResponse(ctx, gw, req, apiKeyName, key, billing, config, idem, ct);
        else
            return await NonStreamResponse(gw, req, apiKeyName, key, billing, config, idem, ct);
    }

    /// <summary>Headers to forward to upstream (whitelist, like sub2api).</summary>
    private static Dictionary<string, string> ExtractForwardableHeaders(IHeaderDictionary headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string[] forward = { "anthropic-version", "anthropic-beta", "user-agent",
            "x-stainless-arch", "x-stainless-os", "x-stainless-package-version",
            "x-stainless-runtime", "x-stainless-runtime-version", "x-stainless-lang",
            "x-client-request-id", "accept-language", "openai-beta", "originator" };
        foreach (var key in forward)
        {
            var v = headers[key].ToString();
            if (!string.IsNullOrEmpty(v)) result[key] = v;
        }
        return result;
    }

    private static async Task<IResult> NonStreamResponse(
        GatewayService gw, ChatRequest req, string apiKeyName, ApiKeyEntity? key,
        BillingService billing, ConfigService config, BillingService.IdempotencyContext idem, CancellationToken ct)
    {
        try
        {
            var resp = await gw.ChatAsync(req, apiKeyName, ct);
            var responseJson = resp.RawPayload is not null
                ? Encoding.UTF8.GetString(resp.RawPayload)
                : JsonSerializer.Serialize(resp, JsonOpts);
            if (key?.UserId is not null)
            {
                var msg = resp.Choices.FirstOrDefault()?.Message;
                var billUsage = BillingService.ReportedUsage(resp.Usage) ?? BillingService.EstimateChatUsage(req, msg?.Content, msg?.ReasoningContent);
                var charge = await billing.ChargeAsync(
                    key, req.ClientModel, billUsage, config,
                    idem.BillingId, idem.RequestHash, idem.TraceRequestId, true,
                    responseJson, "application/json", 200, req.LastUsageLog, CancellationToken.None);
                if (!charge.Charged && charge.Status == "conflict")
                    return Error(409, "idempotency key already used with different request content", "idempotency_conflict");
                if (!charge.Charged && BillingService.RejectionMessage(charge.Status) is { } denial)
                    return Error(402, denial, "insufficient_quota");
            }
            // No model-alias rewrite happened → forward the upstream JSON bytes
            // verbatim (zero re-serialization, unknown fields preserved).
            if (resp.RawPayload is not null)
                return Results.Bytes(resp.RawPayload, "application/json");
            return new StatusTextResult(responseJson, "application/json", 200);
        }
        catch (ModelNotFoundException ex)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            return Error(404, ex.Message, "invalid_request_error");
        }
        catch (ServiceCapacityException ex)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            return Error(503, ex.Message, "server_error");
        }
        catch (UpstreamException ex)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            return UpstreamErrorPassthrough(ex);
        }
        catch (Exception ex)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            // Unexpected (e.g. malformed upstream body → JsonException): still a
            // JSON error — the Blazor /Error page must never leak onto the API.
            return Error(500, ex.Message, "server_error");
        }
    }

    private static async Task<IResult> StreamResponse(
        HttpContext ctx, GatewayService gw, ChatRequest req, string apiKeyName, ApiKeyEntity? key,
        BillingService billing, ConfigService config, BillingService.IdempotencyContext idem, CancellationToken ct)
    {
        // Materialize the first chunk BEFORE starting SSE, so pre-stream failures
        // (unknown model, all services at capacity, upstream 4xx/5xx) get their
        // real HTTP status instead of a 200 + SSE error event.
        await using var iter = gw.StreamAsync(req, apiKeyName, ct).GetAsyncEnumerator(ct);
        StreamChunk? first;
        try
        {
            first = await iter.MoveNextAsync() ? iter.Current : null;
        }
        catch (ModelNotFoundException ex)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            return Error(404, ex.Message, "invalid_request_error");
        }
        catch (ServiceCapacityException ex)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            return Error(503, ex.Message, "server_error");
        }
        catch (UpstreamException ex)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            return UpstreamErrorPassthrough(ex);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            return Results.Empty;
        }
        catch (Exception ex)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            return Error(500, ex.Message, "server_error");
        }

        Usage? finalUsage = first?.Usage;
        var streamedText = new StringBuilder();
        var streamedReasoning = new StringBuilder();
        void CollectText(StreamChunk? c)
        {
            if (c?.Choices is null) return;
            foreach (var ch in c.Choices)
            {
                if (streamedText.Length < 65536 && !string.IsNullOrEmpty(ch.Delta?.Content))
                    streamedText.Append(ch.Delta.Content);
                if (streamedReasoning.Length < 65536 && !string.IsNullOrEmpty(ch.Delta?.ReasoningContent))
                    streamedReasoning.Append(ch.Delta.ReasoningContent);
            }
        }
        CollectText(first);
        try
        {
            await SseWriter.StartSseAsync(ctx.Response);
            if (first is not null)
                await SseWriter.WriteChunkAsync(ctx.Response, first, ct);
            while (await iter.MoveNextAsync())
            {
                if (iter.Current.Usage is { } u) finalUsage = u;
                CollectText(iter.Current);
                await SseWriter.WriteChunkAsync(ctx.Response, iter.Current, ct);
            }
            if (key?.UserId is not null)
            {
                var billUsage = BillingService.ReportedUsage(finalUsage) ?? BillingService.EstimateChatUsage(req, streamedText.ToString(), streamedReasoning.ToString());
                var charge = await billing.ChargeAsync(
                    key, req.ClientModel, billUsage, config,
                    idem.BillingId, idem.RequestHash, idem.TraceRequestId, true,
                    telemetry: req.LastUsageLog, ct: CancellationToken.None);
                if (!charge.Charged && BillingService.RejectionMessage(charge.Status) is { } message)
                {
                    await SseWriter.WriteErrorSafeAsync(ctx.Response, new StreamError("insufficient_quota", message), ct);
                    return Results.Empty;
                }
            }
            await SseWriter.WriteDoneAsync(ctx.Response, ct);
            return Results.Empty;
        }
        catch (UpstreamException ex)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            // Upstream failed mid-stream: emit the real provider error envelope
            // verbatim as an SSE data event, then end the stream (no [DONE]).
            if (JsonBody(ex.UpstreamBody, out var json))
                await SseWriter.WriteRawSafeAsync(ctx.Response, json, ct);
            else
                await SseWriter.WriteErrorSafeAsync(ctx.Response, new StreamError("upstream_error", ex.Message), ct);
            return Results.Empty;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            // Client disconnected — nobody is listening; write nothing.
            return Results.Empty;
        }
        catch (Exception ex)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            await SseWriter.WriteErrorSafeAsync(ctx.Response, new StreamError("upstream_error", ex.Message), ct);
            return Results.Empty;
        }
    }

    private static IResult HandleListModels(ConfigService config)
    {
        var models = config.GetEnabledModelNames().Select(m => new
        {
            id = m,
            @object = "model",
            created = 0,
            owned_by = "easy-gateway",
        });
        return Results.Json(new { @object = "list", data = models });
    }

    private static IResult HandleGetModel(string model, ConfigService config)
    {
        var names = config.GetEnabledModelNames();
        if (!names.Any(n => n.Equals(model, StringComparison.OrdinalIgnoreCase)))
            return Error(404, $"model '{model}' not found", "invalid_request_error");
        return Results.Json(new { id = model, @object = "model", created = 0, owned_by = "easy-gateway" });
    }

    private static async Task<IResult> HandleConnectivity(
        HttpContext ctx, GatewayService gw, ConfigService config, BillingService billing, CancellationToken ct)
    {
        var model = ctx.Request.Query["model"].FirstOrDefault()?.Trim();
        var probeRaw = ctx.Request.Query["probe"].FirstOrDefault()?.Trim();
        var activeProbe = string.Equals(probeRaw, "1", StringComparison.Ordinal) ||
                          string.Equals(probeRaw, "true", StringComparison.OrdinalIgnoreCase);
        return await RunConnectivityCheckAsync(ctx, gw, config, billing, model, activeProbe, ct);
    }

    private static async Task<IResult> HandleConnectivityPost(
        HttpContext ctx, GatewayService gw, ConfigService config, BillingService billing, CancellationToken ct)
    {
        string? model = ctx.Request.Query["model"].FirstOrDefault()?.Trim();
        var activeProbe = false;
        if (ctx.Request.ContentLength is > 0 or null)
        {
            var raw = await ReadBodyAsync(ctx.Request.Body, ct);
            if (raw.Length > 0)
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
                        model = m.GetString()?.Trim();
                    if (doc.RootElement.TryGetProperty("probe", out var p) && (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False))
                        activeProbe = p.GetBoolean();
                }
                catch (JsonException) { /* ignore malformed optional body */ }
            }
        }
        return await RunConnectivityCheckAsync(ctx, gw, config, billing, model, activeProbe, ct);
    }

    private static async Task<IResult> RunConnectivityCheckAsync(
        HttpContext ctx, GatewayService gw, ConfigService config, BillingService billing,
        string? model, bool activeProbe, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var key = ctx.Items["ApiKeyEntity"] as ApiKeyEntity;
        var modelAllowed = string.IsNullOrEmpty(model) || CheckModelPermission(ctx, config, model);
        var (modelAvailable, upstreamReady, candidateServices, upstreamErr) =
            await gw.ProbeModelConnectivityAsync(model, activeProbe, ct);
        var bill = await billing.InspectConnectivityAsync(key, ct);
        sw.Stop();

        string msg;
        if (!modelAvailable)
            msg = upstreamErr ?? $"未找到模型 '{model}'";
        else if (!modelAllowed)
            msg = $"当前 API Key 无权访问模型 '{model}'";
        else if (!upstreamReady)
            msg = upstreamErr ?? "上游模型服务暂不可用";
        else if (!bill.BillingOk)
        {
            var balStr = bill.BalanceCny is { } b ? $"（当前余额 ¥{b:0.####}）" : "";
            msg = $"网关与密钥验证已通过，但余额或配额不足{balStr}：{bill.BillingError ?? "insufficient balance"}";
        }
        else
            msg = "网关连通与模型配额均正常";

        return Results.Json(new
        {
            ok = true,
            reachable = true,
            authenticated = true,
            app = "YuSwitch",
            model = model ?? "",
            model_available = modelAvailable,
            model_allowed = modelAllowed,
            upstream_ready = upstreamReady,
            candidate_services = candidateServices,
            upstream_error = upstreamErr,
            billing_ok = bill.BillingOk,
            billing_error = bill.BillingError,
            balance_cny = bill.BalanceCny,
            balance_usd = bill.BalanceUsd,
            currency = bill.Currency,
            latency_ms = sw.ElapsedMilliseconds,
            message = msg,
        }, JsonOpts);
    }

    private static async Task<IResult> HandleEmbeddings(
        HttpContext ctx, GatewayService gw, ConfigService config, BillingService billing, CancellationToken ct)
    {
        var rawBody = await ReadBodyAsync(ctx.Request.Body, ct);
        JsonElement body;
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            body = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return Error(400, $"invalid request body: {ex.Message}", "invalid_request_error");
        }
        // Manual parse: OpenAI "input" is a union (string | string[] | token
        // arrays); typed binding would reject the plain-string form.
        var model = body.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String
            ? m.GetString() ?? "" : "";
        if (model.Length == 0)
            return Error(400, "model is required", "invalid_request_error");

        var input = new List<string>();
        var tokenInputCount = 0;
        if (body.TryGetProperty("input", out var inp))
        {
            if (inp.ValueKind == JsonValueKind.String)
                input.Add(inp.GetString() ?? "");
            else if (inp.ValueKind == JsonValueKind.Array)
            {
                var items = inp.EnumerateArray().ToList();
                if (items.Count > 0 && items[0].ValueKind == JsonValueKind.Number)
                {
                    // Single token array: input: [11, 22, 33]
                    tokenInputCount = items.Count;
                }
                else
                {
                    foreach (var e in items)
                    {
                        if (e.ValueKind == JsonValueKind.String)
                            input.Add(e.GetString() ?? "");
                        else if (e.ValueKind == JsonValueKind.Array)
                            tokenInputCount += e.GetArrayLength(); // Nested token arrays: [[11, 22], [33]]
                        else
                            return Error(400, "unsupported input item type", "invalid_request_error");
                    }
                }
            }
        }
        if (input.Count == 0 && tokenInputCount == 0)
            return Error(400, "input is required", "invalid_request_error");

        var userField = body.TryGetProperty("user", out var uProp) && uProp.ValueKind == JsonValueKind.String
            ? uProp.GetString()
            : null;

        if (!CheckModelPermission(ctx, config, model))
            return Error(403, "model not allowed for this api key", "invalid_request_error");

        var apiKeyName = ctx.Items["ApiKeyName"] as string ?? "";
        var key = ctx.Items["ApiKeyEntity"] as ApiKeyEntity;
        var idem = BillingService.CreateContext(ctx.Request, "POST /v1/embeddings", rawBody);
        ctx.Response.Headers["X-Request-Id"] = idem.TraceRequestId;
        var decision = await billing.PrepareRequestAsync(key, idem, ct);
        if (decision.Kind == "denied")
            return Error(402, decision.ErrorMessage ?? "insufficient balance", "insufficient_quota");
        if (decision.Kind == "conflict")
            return Error(409, decision.ErrorMessage ?? "idempotency conflict", "idempotency_conflict");
        if (decision.Kind == "replay")
            return new StatusTextResult(decision.ReplayBody!, decision.ReplayContentType ?? "application/json", decision.ReplayStatusCode ?? 200);

        var req = new EmbeddingRequest
        {
            Model = model,
            ClientModel = model,
            Input = input,
            TokenInputCount = tokenInputCount,
            User = userField,
            OriginalPayload = rawBody,
            TraceRequestId = idem.TraceRequestId,
            BillingId = idem.BillingId,
            BillingRequestHash = idem.RequestHash,
            BillingUserId = key?.UserId,
            BillingApiKeyId = key?.Id,
            BillingGroupId = key?.GroupId,
        };
        try
        {
            var resp = await gw.EmbedAsync(req, model, apiKeyName, ct);
            var responseJson = resp.RawPayload is { Length: > 0 }
                ? Encoding.UTF8.GetString(resp.RawPayload)
                : JsonSerializer.Serialize(resp, JsonOpts);
            if (key?.UserId is not null)
            {
                var billUsage = BillingService.ReportedUsage(resp.Usage) ?? (req.TokenInputCount > 0
                    ? new Usage { PromptTokens = req.TokenInputCount, TotalTokens = req.TokenInputCount }
                    : BillingService.EstimateEmbeddingUsage(req));
                var charge = await billing.ChargeAsync(
                    key, model, billUsage, config,
                    idem.BillingId, idem.RequestHash, idem.TraceRequestId, true,
                    responseJson, "application/json", 200, req.LastUsageLog, CancellationToken.None);
                if (!charge.Charged && charge.Status == "conflict")
                    return Error(409, "idempotency key already used with different request content", "idempotency_conflict");
                if (!charge.Charged && BillingService.RejectionMessage(charge.Status) is { } denial)
                    return Error(402, denial, "insufficient_quota");
            }
            if (resp.RawPayload is { Length: > 0 })
                return Results.Bytes(resp.RawPayload, "application/json");
            return new StatusTextResult(responseJson, "application/json", 200);
        }
        catch (ModelNotFoundException ex)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            return Error(404, ex.Message + " (embeddings requires a model flagged 支持Embeddings)", "invalid_request_error");
        }
        catch (ServiceCapacityException ex)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            return Error(503, ex.Message, "server_error");
        }
        catch (UpstreamException ex)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            return UpstreamErrorPassthrough(ex);
        }
        catch (Exception ex)
        {
            await billing.MarkFailedAsync(key, idem.BillingId, idem.IsClientIdempotencyKey, CancellationToken.None);
            return Error(500, ex.Message, "server_error");
        }
    }

    private static bool CheckModelPermission(HttpContext ctx, ConfigService config, string model)
    {
        var snap = config.Snapshot;
        if (snap.ApiKeys.Count == 0) return true; // open mode
        var keyValue = ctx.Items["ApiKey"] as string;
        var key = snap.ApiKeys.FirstOrDefault(k => k.KeyValue == keyValue);
        return key?.AllowsModel(model) ?? false;
    }

    private static IResult Error(int status, string message, string type) =>
        Results.Json(new ErrorResponse { Error = new ErrorDetail { Message = message, Type = type } },
            JsonSerializerOptions, statusCode: status);

    /// <summary>Pass through an upstream failure verbatim: reuse the upstream
    /// HTTP status and, when the upstream body is JSON, return it untouched so
    /// clients see the real provider error envelope (e.g. OpenAI
    /// {error:{message,type,code}}). Falls back to the gateway envelope.</summary>
    private static IResult UpstreamErrorPassthrough(UpstreamException ex)
    {
        if (JsonBody(ex.UpstreamBody, out var json))
            return new StatusTextResult(json, "application/json", (int)ex.StatusCode);
        return Error((int)ex.StatusCode, ex.Message, "upstream_error");
    }

    private static async Task<byte[]> ReadBodyAsync(Stream body, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await body.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    private static bool JsonBody(string body, out string json)
    {
        json = body;
        if (string.IsNullOrWhiteSpace(body)) return false;
        try { using var doc = JsonDocument.Parse(body); return true; }
        catch (JsonException) { return false; }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };
    private static readonly JsonSerializerOptions JsonSerializerOptions = JsonOpts;
}
