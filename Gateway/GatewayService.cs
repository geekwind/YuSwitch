using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YuSwitch.Data.Entities;
using YuSwitch.Models;
using YuSwitch.Providers;
using YuSwitch.Providers.OpenAI;
using YuSwitch.Services;

namespace YuSwitch.Gateway;

/// <summary>
/// Core gateway orchestrator: given a chat request, resolve candidate
/// services, build providers, and execute with failover (retry on the same
/// provider, then fall back to the next candidate service). Replaces the
/// legacy Go dispatchToServiceHandler + the "failure = 500" behavior.
/// </summary>
public class GatewayService
{
    private readonly IProviderRegistry _registry;
    private readonly ConfigService _config;
    private readonly UsageService _usage;
    private readonly AppSettingsService _settings;
    private readonly WebSearchService _webSearch;
    private readonly ILogger<GatewayService> _log;
    private readonly RealtimeNotificationService? _notifications;

    // In-memory dispatch trace (ring buffer of last 64 dispatches) for
    // testing/observability — exposes which service handled each request,
    // keyed by session id. Read via /admin/dispatch-trace.
    private static readonly Queue<DispatchTrace> _trace = new();
    private const int TraceLimit = 64;

    // Per-(model, priority-tier) round-robin counter for weighted round-robin
    // load balancing. Survives across requests within the process so traffic
    // strictly alternates across same-priority services (ABAB for equal
    // weights, AAAB for weight 3 vs 1). Single-instance: sufficient and exact;
    // under multi-instance deployment each instance rotates independently
    // (still distributes overall, just not globally strict). Retained as the
    // tie-breaker when adaptive scores are exactly equal (e.g. cold start).
    private static readonly ConcurrentDictionary<string, int> _rrCounters = new();

    // Last winning service per model|tier — the stickiness anchor. Reads/writes
    // are racy-by-design (worst case: one extra switch), no lock needed.
    private static readonly ConcurrentDictionary<string, int> _lastPicked = new();

    // Per-service runtime state (in-flight, EWMA latency, circuit breaker,
    // concurrency semaphore, QPS/QPM buckets) for adaptive load balancing.
    // static + single-instance → exact, no DI needed.
    private static readonly ServiceStateTable _states = new();

    public static IReadOnlyList<DispatchTrace> DispatchTraces
    {
        get { lock (_trace) { return _trace.ToList(); } }
    }

    /// <summary>Live per-service adaptive-LB snapshot for /admin/service-state.
    /// Iterates the CONFIG services (not just the lazily-created runtime table)
    /// so services with no traffic yet still show up, joined with the latest
    /// proactive health-probe result when probing is enabled.</summary>
    public IReadOnlyList<object> ServiceStates()
    {
        var lb = ReadLbConfig();
        var probes = HealthProbeService.Results;
        return _config.Snapshot.Services
            .Where(s => s.Enabled)
            .Select(svc =>
            {
                var snap = _states.Get(svc.Id).Snapshot(lb, svc.Weight);
                probes.TryGetValue(svc.Id, out var probe);
                return (object)new
                {
                    serviceId = svc.Id,
                    name = svc.Name,
                    weight = svc.Weight,
                    inFlight = snap.InFlight,
                    ewmaMs = snap.EwmaMs,
                    score = snap.Score,
                    breakerOpen = snap.BreakerOpen,
                    consecutiveFailures = snap.ConsecutiveFailures,
                    openCount = snap.OpenCount,
                    cooldownRemainingMs = snap.CooldownRemainingMs,
                    probeOk = probe?.Ok,
                    probeLatencyMs = probe?.LatencyMs,
                    probeError = probe?.Error,
                    probeAt = probe?.At,
                };
            }).ToList();
    }

    private static LbConfig ReadLbConfigStatic(AppSettingsService s) => new(
        Alpha: s.LbEwmaAlpha,
        ColdStartMs: s.LbColdStartMs,
        BreakerThreshold: s.BreakerFailureThreshold,
        BreakerCooldownBaseMs: s.BreakerCooldownBaseS * 1000,
        Soft429PenaltyMs: s.Breaker429PenaltyMs,
        Soft429WindowMs: s.Breaker429WindowS * 1000,
        InFlightPenaltyMs: s.InFlightPenaltyMs,
        EwmaDecayS: s.EwmaDecayS,
        StickyFactor: s.LbStickyFactor,
        RateLimitEnabled: s.RateLimitEnabled);

    private static void RecordTrace(string model, string? session, string serviceName, int priority, int weight, bool success)
    {
        lock (_trace)
        {
            _trace.Enqueue(new DispatchTrace(DateTime.Now, model, session ?? "", serviceName, priority, weight, success));
            while (_trace.Count > TraceLimit) _trace.Dequeue();
        }
    }

    public GatewayService(IProviderRegistry registry, ConfigService config,
        UsageService usage, AppSettingsService settings, WebSearchService webSearch,
        ILogger<GatewayService> log, RealtimeNotificationService? notifications = null)
    {
        _registry = registry; _config = config; _usage = usage; _settings = settings;
        _webSearch = webSearch; _log = log; _notifications = notifications;
    }

    private LbConfig ReadLbConfig() => ReadLbConfigStatic(_settings);

    /// <summary>Checks model routing + optional free upstream /models probe without burning chat tokens.</summary>
    public async Task<(bool ModelAvailable, bool UpstreamReady, int CandidateServices, string? Error)> ProbeModelConnectivityAsync(
        string? model, bool activeProbe, CancellationToken ct)
    {
        var lb = ReadLbConfig();
        List<(ServiceEntity Service, ModelEntity Model)> candidates;
        if (string.IsNullOrWhiteSpace(model))
        {
            var enabledModels = _config.GetEnabledModelNames();
            if (enabledModels.Count == 0)
            {
                var enabledSvcs = _config.Snapshot.Services.Count(s => s.Enabled);
                return (enabledSvcs > 0, enabledSvcs > 0, enabledSvcs, enabledSvcs > 0 ? null : "暂无已启用的上游服务");
            }
            candidates = _config.FindServicesForModel(enabledModels[0]);
        }
        else
        {
            candidates = _config.FindServicesForModel(model.Trim());
            if (candidates.Count == 0)
                return (false, false, 0, $"未找到可用模型 '{model.Trim()}'");
        }

        if (!activeProbe)
        {
            var openAny = candidates.Any(c => _states.Get(c.Service.Id).IsAvailable(lb));
            return (true, openAny, candidates.Count, openAny ? null : "上游服务熔断冷却或并发已满");
        }

        string? lastErr = null;
        foreach (var (svc, _) in candidates)
        {
            if (!_states.Get(svc.Id).IsAvailable(lb))
            {
                lastErr = $"服务 {svc.Name} 处于熔断冷却中";
                continue;
            }
            try
            {
                var provider = _registry.Create(svc);
                if (provider is IModelListable listable)
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(6));
                    await listable.ListModelsAsync(cts.Token);
                }
                return (true, true, candidates.Count, null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                lastErr = $"上游 {svc.Name} 连通探测超时 (6s)";
            }
            catch (Exception ex)
            {
                lastErr = $"上游 {svc.Name} 探测失败: {ex.Message}";
            }
        }
        return (true, false, candidates.Count, lastErr ?? "上游服务暂不可用");
    }

    private static bool HasVisionContent(ChatRequest req) =>
        req.Messages.Any(m => m.Parts?.Any(p => p.Type is "image_url" or "image") == true);

    public async Task<ChatResponse> ChatAsync(ChatRequest req, string apiKeyName, CancellationToken ct)
    {
        var requireVision = HasVisionContent(req);
        var candidates = ResolveCandidates(req.Model, req.SessionId, req.BillingGroupId, req.BillingUserId, requireVision);
        if (candidates.Count == 0)
            throw new ModelNotFoundException(requireVision ? $"{req.Model} (image input requires a model flagged 支持Vision)" : req.Model);

        // Gateway-side web search: enrich exactly once, based on the first
        // (preferred) candidate's service config. Failover candidates reuse the
        // already-enriched request, so the search runs once per client request.
        if (!req.SearchHandled)
        {
            await _webSearch.EnrichAsync(req, candidates[0].Service, ct);
            req.SearchHandled = true;
        }

        // simulate (non-streaming) does a two-round function call; streaming
        // simulate already fell back to inject inside EnrichAsync.
        if (req.WebSearch?.Mode == "simulate")
            return await SimulateSearchAsync(req, apiKeyName, candidates, ct);

        return await ChatOnceAsync(req, apiKeyName, candidates, ct);
    }

    private async Task<ChatResponse> ChatOnceAsync(ChatRequest req, string apiKeyName,
        List<(ServiceEntity Service, ModelEntity Model)> candidates, CancellationToken ct)
    {
        // Key ResolveCandidates was called with — ApplyRedirect mutates req.Model
        // per attempt, so capture it now for the sticky-anchor update on success.
        var stickyModel = req.Model;
        Exception? lastErr = null;
        var capacitySkipped = 0;   // candidates skipped because TryEnter refused (at cap)
        foreach (var (svc, model) in candidates)
        {
            var st = _states.Get(svc.Id);
            var lim = svc.GetLimit();
            // Acquire the in-flight/concurrency/rate slot for this attempt. If the
            // service just hit its cap between selection and now, skip to the next
            // candidate rather than queue. Scope the lease around provider setup too.
            if (!st.TryEnter(lim, out var lease)) { capacitySkipped++; continue; }
            using var slot = lease;

            var provider = _registry.Create(svc);
            ApplyRedirect(req, svc, model);
            _log.LogDebug("ChatAsync dispatch: model={Model} session={Session} -> service={Svc} upstream={Up} (pri={Pri} w={W})",
                req.ClientModel, req.SessionId ?? "-", svc.Name, req.Model, svc.Priority, svc.Weight);
            var sw = StopwatchStart();
            // The upstream HttpClient has NO timeout of its own, so the gateway
            // always bounds the call: per-service TimeoutSeconds, else the
            // global default (Settings).
            var effTimeoutS = lim.TimeoutSeconds > 0 ? lim.TimeoutSeconds : _settings.RequestTimeoutDefaultS;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(effTimeoutS));
            var effCt = timeoutCts.Token;
            try
            {
                var resp = await provider.ChatAsync(req, effCt);
                var respMsg = resp.Choices.FirstOrDefault()?.Message;
                // Thinking models may burn the whole token budget on reasoning
                // and return no content — log the reasoning so the call log
                // explains "success but empty response".
                var preview = !string.IsNullOrEmpty(respMsg?.Content)
                    ? respMsg!.Content
                    : !string.IsNullOrEmpty(respMsg?.ReasoningContent) ? "[思考] " + respMsg!.ReasoningContent : null;
                // Adaptive feedback: record latency into the EWMA and close the breaker.
                st.ObserveSample(ElapsedMs(sw), ReadLbConfig());
                st.OnSuccess();
                _lastPicked[$"{stickyModel}|{svc.Priority}"] = svc.Id;   // sticky anchor
                var logEntry = BuildLog(svc, model, req, apiKeyName, resp.Usage, sw, true, 200, null,
                    responsePreview: preview);
                if (req.BillingUserId is not null)
                {
                    req.LastUsageLog = logEntry;
                }
                else
                {
                    await _usage.RecordAsync(logEntry);
                }
                // Notify service state change (breaker closed)
                _notifications?.Broadcast("service-state", new() { Service = svc.Name });
                RecordTrace(req.ClientModel.Length > 0 ? req.ClientModel : req.Model, req.SessionId, svc.Name, svc.Priority, svc.Weight, true);
                return resp;
            }
            catch (Exception ex)
            {
                // The CLIENT disconnected/cancelled (outer ct) — the upstream may be
                // perfectly healthy. Don't count it toward the breaker and don't
                // failover with an already-dead token; just surface the cancellation.
                // (effCt-only cancellation = our per-service timeout → still Hard.)
                if (ex is OperationCanceledException && ct.IsCancellationRequested)
                {
                    await _usage.RecordAsync(BuildLog(svc, model, req, apiKeyName, null, sw, false, 499, "client disconnected"));
                    throw;
                }
                lastErr = ex;
                // Adaptive feedback: hard failures trip the breaker; 429 de-weights.
                var kind = Classify(ex);
                ApplyToBreaker(st, kind, ReadLbConfig());
                _log.LogWarning(ex, "provider {Type} failed for {Model} ({Kind})", svc.ProviderType, req.Model, kind);
                await _usage.RecordAsync(BuildLog(svc, model, req, apiKeyName, null, sw, false, ex is UpstreamException ue ? (int)ue.StatusCode : 500, ex.Message));
                RecordTrace(req.ClientModel.Length > 0 ? req.ClientModel : req.Model, req.SessionId, svc.Name, svc.Priority, svc.Weight, false);
                // Notify service state change (breaker may have opened)
                _notifications?.Broadcast("service-state", new() { Service = svc.Name });
                // A caller error (400/422/... — NOT 401/403) is the CLIENT's
                // problem, not this upstream's health — retrying it against every
                // other upstream would just burn quota and latency. 401/403 are
                // AuthError and fall through to failover (a different account may
                // be authorized). Surface only CallerError immediately.
                if (kind == FailureKind.CallerError)
                    throw;
                // otherwise continue to next candidate (failover)
            }
        }
        // lastErr == null with candidates present means every candidate refused
        // entry — that's capacity exhaustion (503), not a missing model (404).
        throw lastErr ?? (capacitySkipped > 0
            ? new ServiceCapacityException(req.Model)
            : new ModelNotFoundException(req.Model));
    }

    /// <summary>Two-round web search simulation. Round 1 lets the upstream model
    /// decide to call the web_search function tool; when it does, the gateway
    /// runs the search itself and feeds the results back in round 2. Any other
    /// tool call (or no tool call) passes through untouched — the client
    /// executes its own tools. Each round records its own usage log row.</summary>
    private async Task<ChatResponse> SimulateSearchAsync(ChatRequest req, string apiKeyName,
        List<(ServiceEntity Service, ModelEntity Model)> candidates, CancellationToken ct)
    {
        var round1 = await ChatOnceAsync(req, apiKeyName, candidates, ct);
        var msg = round1.Choices.FirstOrDefault()?.Message;
        if (msg?.ToolCalls is { Count: > 0 } calls &&
            calls.All(c => c.Type == "function" && c.Function.Name == "web_search"))
        {
            var query = ParseQueryFromArgs(calls[0].Function.Arguments);
            var intent = req.WebSearch;
            if (!string.IsNullOrWhiteSpace(query) && intent is not null)
            {
                string results;
                try
                {
                    results = await _webSearch.SearchAsync(query, intent.MaxResults, intent.ApiKey ?? "", ct);
                }
                catch (Exception ex)
                {
                    // Hand the failure to the model so it can explain to the
                    // client instead of dying mid-conversation.
                    results = $"[web search failed: {ex.Message}]";
                }
                // Echo the assistant tool_call, then the tool result, so the
                // upstream sees a consistent function-calling conversation.
                req.Messages.Add(new ChatMessage { Role = "assistant", Content = null, ToolCalls = calls });
                req.Messages.Add(new ChatMessage { Role = "tool", ToolCallId = calls[0].Id, Content = results });
                // ApplyRedirect rewrote req.Model to the upstream name in round 1;
                // restore the client alias so round 2 resolves cleanly.
                req.Model = req.ClientModel;
                return await ChatOnceAsync(req, apiKeyName, candidates, ct);
            }
        }
        return round1;
    }

    private static string ParseQueryFromArgs(string args)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(args) ? "{}" : args);
            return doc.RootElement.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String
                ? q.GetString() ?? ""
                : "";
        }
        catch
        {
            return "";
        }
    }

    public async IAsyncEnumerable<StreamChunk> StreamAsync(
        ChatRequest req, string apiKeyName, [EnumeratorCancellation] CancellationToken ct)
    {
        var requireVision = HasVisionContent(req);
        var candidates = ResolveCandidates(req.Model, req.SessionId, req.BillingGroupId, req.BillingUserId, requireVision);
        if (candidates.Count == 0)
            throw new ModelNotFoundException(requireVision ? $"{req.Model} (image input requires a model flagged 支持Vision)" : req.Model);

        // Gateway-side web search, once per request (simulate falls back to
        // inject inside EnrichAsync, so streaming never does two rounds).
        if (!req.SearchHandled)
        {
            await _webSearch.EnrichAsync(req, candidates[0].Service, ct);
            req.SearchHandled = true;
        }

        // Key ResolveCandidates was called with — ApplyRedirect mutates req.Model
        // per attempt, so capture it now for the sticky-anchor update on success.
        var stickyModel = req.Model;
        var sw = StopwatchStart();
        Exception? lastErr = null;
        var lb = ReadLbConfig();

        // Phase 1: pre-stream failover. Try each candidate until one yields
        // its first chunk. We can only fall back BEFORE bytes are on the wire.
        // Once a first chunk is obtained, switch to straight enumeration (no
        // catch — errors after this point surface as stream-error events in
        // the endpoint layer).
        IAsyncEnumerator<StreamChunk>? iter = null;
        StreamChunk? firstChunk = null;
        ServiceEntity? activeSvc = null;
        ModelEntity? activeModel = null;
        ServiceRuntimeState? activeState = null;
        ServiceRuntimeState.RuntimeLease? activeLease = null;
        // Linked source of the WINNING attempt — survives into Phase 2 so client
        // cancellation (and the mid-stream idle timeout) always propagates into
        // the provider's reads. Disposed in Phase 2's finally.
        CancellationTokenSource? liveCts = null;
        var capacitySkipped = 0;

        foreach (var (svc, model) in candidates)
        {
            var st = _states.Get(svc.Id);
            var lim = svc.GetLimit();
            // Acquire the in-flight/concurrency/rate slot for the winning provider.
            // Skip (don't queue) a service that hit its cap between selection and now.
            if (!st.TryEnter(lim, out var lease)) { capacitySkipped++; continue; }

            // The upstream HttpClient has no timeout of its own; this bounds the
            // wait for the FIRST chunk (per-service TimeoutSeconds, else the
            // global default). NOT 'using': on success the source is promoted to
            // liveCts; on failure it is disposed inside the catch below.
            var effTimeoutS = lim.TimeoutSeconds > 0 ? lim.TimeoutSeconds : _settings.RequestTimeoutDefaultS;
            var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(TimeSpan.FromSeconds(effTimeoutS));
            var effCt = attemptCts.Token;
            Task<bool>? firstRead = null;
            try
            {
                var provider = _registry.Create(svc);
                ApplyRedirect(req, svc, model);
                iter = provider.StreamAsync(req, effCt).GetAsyncEnumerator(effCt);
                // WaitAsync(effCt) lets the linked timeout cancel the first-chunk
                // wait even if the provider doesn't poll ct promptly.
                firstRead = iter.MoveNextAsync().AsTask();
                if (!await firstRead.WaitAsync(effCt))
                    throw new UpstreamException(System.Net.HttpStatusCode.BadGateway, "empty upstream stream");
                firstChunk = iter.Current;
                activeSvc = svc;
                activeModel = model;
                activeState = st;
                activeLease = lease;
                // Adaptive feedback: record TTFT into the EWMA and close the breaker.
                var ttft0 = ElapsedMs(sw);
                st.ObserveSample(ttft0, lb);
                st.OnSuccess();
                _lastPicked[$"{stickyModel}|{svc.Priority}"] = svc.Id;   // sticky anchor
                // Notify service state change (breaker closed)
                _notifications?.Broadcast("service-state", new() { Service = svc.Name });
                // First chunk in hand: clear the first-byte deadline and promote
                // the linked source to liveCts for Phase 2.
                attemptCts.CancelAfter(Timeout.InfiniteTimeSpan);
                liveCts = attemptCts;
                break; // got a first chunk (or clean empty), use this provider
            }
            catch (Exception ex)
            {
                // The CLIENT disconnected/cancelled (outer ct) — not an upstream
                // failure. Release the slot, dispose the attempt, and surface the
                // cancellation without breaker credit or failover (every remaining
                // candidate would instantly "fail" on the same dead token).
                // (effCt-only cancellation = our first-chunk timeout → still Hard.)
                lease!.Dispose();
                await ReleaseStreamAsync(iter, attemptCts, firstRead);
                iter = null;
                if (ex is OperationCanceledException && ct.IsCancellationRequested)
                {
                    await _usage.RecordAsync(BuildLog(svc, model, req, apiKeyName, null, sw, false, 499, "client disconnected"));
                    throw;
                }
                lastErr = ex;
                var kind = Classify(ex);
                ApplyToBreaker(st, kind, lb);
                _log.LogWarning(ex, "stream provider {Type} failed pre-stream for {Model} ({Kind})", svc.ProviderType, req.Model, kind);
                // Notify service state change (breaker may have opened)
                _notifications?.Broadcast("service-state", new() { Service = svc.Name });
                await _usage.RecordAsync(BuildLog(svc, model, req, apiKeyName, null, sw, false,
                    ex is UpstreamException ue ? (int)ue.StatusCode : 500, ex.Message));
                RecordTrace(req.ClientModel.Length > 0 ? req.ClientModel : req.Model, req.SessionId, svc.Name, svc.Priority, svc.Weight, false);
                // A caller error (400/422/... — NOT 401/403) is the client's
                // problem — don't replay it against the remaining upstreams.
                // 401/403 are AuthError and fall through to failover.
                if (kind == FailureKind.CallerError)
                    throw;
                // loop to next candidate
            }
        }

        if (iter is null || activeSvc is null || activeState is null)
            throw lastErr ?? (capacitySkipped > 0
                ? new ServiceCapacityException(req.Model)
                : new ModelNotFoundException(req.Model));

        // Phase 2: stream through. The in-flight slot for the winning provider was
        // acquired in Phase 1; it MUST be released when the stream ends for ANY
        // reason — normal end, consumer break/disconnect, or exception. yield is
        // illegal inside try-with-catch (CS1626) but legal inside try-with-finally,
        // and await is allowed in the finally of an async iterator. So all yields
        // sit in one try whose finally releases the slot and disposes the enumerator.
        Usage? usage = null;
        long ttft = ElapsedMs(sw);   // first chunk already obtained → TTFT known
        var respPreview = new System.Text.StringBuilder(256);
        var reasoningPreview = new System.Text.StringBuilder(256);
        var idleTimeout = TimeSpan.FromSeconds(_settings.StreamIdleTimeoutS);
        Task<bool>? moveTask = null;
        var terminated = false;
        try
        {
            if (firstChunk is not null)
            {
                if (firstChunk.Usage is { } u1) usage = u1;
                AccumulatePreview(respPreview, reasoningPreview, firstChunk);
                yield return firstChunk;
            }
            while (true)
            {
                moveTask = iter.MoveNextAsync().AsTask();
                bool hasNext;
                try
                {
                    // Bounded by BOTH the idle timeout and the client ct: an
                    // upstream that goes silent mid-stream no longer hangs the
                    // request (leaking its in-flight slot and connection) forever.
                    hasNext = await moveTask.WaitAsync(idleTimeout, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    var failure = ex;
                    if (ex is TimeoutException)
                    {
                        // Idle timeout fired: cancel the linked source so the
                        // provider's pending read unblocks and the enumerator can
                        // unwind in the finally below.
                        if (liveCts is not null) await liveCts.CancelAsync();
                        failure = new UpstreamIdleTimeoutException(_settings.StreamIdleTimeoutS);
                    }
                    // Bytes are already on the wire so failover is impossible, but
                    // a mid-stream failure is still a health signal: feed the
                    // breaker and the call log before the endpoint emits an SSE
                    // error event. (yield can't sit in a try-with-catch — that's
                    // why this catch wraps only MoveNextAsync, never a yield.)
                    terminated = true;
                    ApplyToBreaker(activeState, Classify(failure), lb);
                    // Notify service state change (breaker may have opened) —
                    // same signal the pre-stream failure path emits.
                    _notifications?.Broadcast("service-state", new() { Service = activeSvc.Name });
                    await _usage.RecordAsync(BuildLog(activeSvc, activeModel!, req, apiKeyName, usage, sw, false,
                        failure is UpstreamException ue ? (int)ue.StatusCode : 500, failure.Message, ttftMs: ttft));
                    throw failure;
                }
                if (!hasNext) { terminated = true; break; }
                var chunk = iter.Current;
                if (chunk.Usage is { } u2) usage = u2;
                AccumulatePreview(respPreview, reasoningPreview, chunk);
                yield return chunk;
            }
        }
        finally
        {
            activeLease?.Dispose();      // guaranteed release on every exit path
            await ReleaseStreamAsync(iter, liveCts!, moveTask);
            if (!terminated && ct.IsCancellationRequested)
                await _usage.RecordAsync(BuildLog(activeSvc, activeModel!, req, apiKeyName, usage, sw,
                    false, 499, "client disconnected", ttftMs: ttft, responsePreview: respPreview.ToString()));
        }
        // Thinking models may produce only reasoning (content empty) — fall
        // back to the reasoning text so the call log explains the empty body.
        var finalPreview = respPreview.Length > 0
            ? respPreview.ToString()
            : reasoningPreview.Length > 0 ? "[思考] " + reasoningPreview : "";
        var streamLog = BuildLog(activeSvc, activeModel!, req, apiKeyName, usage, sw, true, 200, null,
            ttftMs: ttft, responsePreview: finalPreview);
        if (req.BillingUserId is not null)
        {
            req.LastUsageLog = streamLog;
        }
        else
        {
            await _usage.RecordAsync(streamLog);
        }
    }

    // WaitAsync may signal cancellation before the provider has unwound its
    // read. Async iterators cannot be disposed concurrently with MoveNextAsync.
    private async Task ReleaseStreamAsync(IAsyncEnumerator<StreamChunk>? iter, CancellationTokenSource source, Task<bool>? read)
    {
        async Task FinishAsync()
        {
            using (source)
            {
                if (read is { IsCompletedSuccessfully: false })
                {
                    try { await read; } catch { /* failure handled by the request */ }
                }
                if (iter is not null)
                {
                    try { await iter.DisposeAsync(); }
                    catch (Exception ex) { _log.LogWarning(ex, "Failed to dispose upstream stream"); }
                }
            }
        }

        if (read is { IsCompleted: false })
        {
            await source.CancelAsync();
            _ = FinishAsync();
        }
        else await FinishAsync();
    }

    private static void AccumulatePreview(System.Text.StringBuilder content,
        System.Text.StringBuilder reasoning, StreamChunk chunk)
    {
        if (chunk.Choices is null) return;
        foreach (var c in chunk.Choices)
        {
            if (content.Length < 256 && !string.IsNullOrEmpty(c.Delta?.Content))
                content.Append(c.Delta.Content);
            if (reasoning.Length < 256 && !string.IsNullOrEmpty(c.Delta?.ReasoningContent))
                reasoning.Append(c.Delta.ReasoningContent);
        }
        if (content.Length > 256) content.Length = 256;
        if (reasoning.Length > 256) reasoning.Length = 256;
    }

    /// <summary>
    /// Resolve candidate services for a model, ordered by:
    ///  - Priority ascending (lower = higher precedence; tried first as the
    ///    primary tier, higher-priority tiers are failover backups).
    ///  - Within the same priority tier, the PRIMARY candidate is chosen by
    ///    ADAPTIVE SCORING: filter out services whose breaker is cooling or whose
    ///    concurrency/rate capacity is exhausted, then score the rest by
    ///    EWMA(latency/TTFT) × (in-flight+1) ÷ Weight and pick the minimum. A
    ///    busy/slow service scores worse and yields traffic to its peers — this
    ///    is what makes concurrent requests spread by live load, not just config.
    ///    STICKY HYSTERESIS: the last service that succeeded for this model|tier
    ///    keeps winning while its score ≤ best × LbStickyFactor, so healthy peers
    ///    don't flap per request (flapping discards upstream prompt caches).
    ///    If a SessionId is given (explicit X-Session-Id header only — clients'
    ///    user/user_id no longer trigger this), the primary is instead pinned by
    ///    a stable hash (sticky session affinity) and bypasses scoring.
    ///    Remaining candidates in the tier keep weight-desc order as failover.
    /// </summary>
    private List<(ServiceEntity Service, ModelEntity Model)> ResolveCandidates(
        string model, string? sessionId, int? groupId = null, int? userId = null, bool requireVision = false)
    {
        List<(ServiceEntity Service, ModelEntity Model)> ordered;
        if (model.Equals("random", StringComparison.OrdinalIgnoreCase))
        {
            var all = _config.GetEnabledModelNames();
            ordered = _config.FindServicesForModel(all.Count > 0 ? all[0] : "random");
        }
        else
        {
            ordered = _config.FindServicesForModel(model);
        }

        if (requireVision)
            ordered = ordered.Where(c => c.Model.SupportsVision).ToList();

        if (ordered.Count > 0 && _config.FindGroup(groupId) is { } group)
        {
            var allowedSvcs = group.GetAllowedServiceIds();
            if (allowedSvcs.Count > 0)
                ordered = ordered.Where(c => allowedSvcs.Contains(c.Service.Id)).ToList();

            if (group.ProfitControlEnabled && ordered.Count > 0)
            {
                var (_, _, downstreamRate) = _config.ResolveRateMultiplier(userId, group, DateTime.Now);
                var maxUpstreamMult = downstreamRate * (1.0m - group.ProfitMinMargin - group.ProfitSafetyBuffer);
                ordered = ordered.Where(c => c.Service.CostMultiplier <= maxUpstreamMult).ToList();
                if (ordered.Count == 0)
                    throw new ServiceCapacityException(model);
            }
        }

        if (ordered.Count <= 1)
            return ordered;

        var lb = ReadLbConfig();

        // Group by priority tier; primary chosen per tier, rest as fallback.
        var result = new List<(ServiceEntity, ModelEntity)>();
        foreach (var tier in ordered.GroupBy(c => c.Item1.Priority).OrderBy(g => g.Key))
        {
            var tierList = tier.ToList();

            // Sticky session: deterministic hash pins the primary on the FULL tier
            // (scoring/rate-limit are advisory; an explicit session must not be
            // routed away by a momentarily-busy preferred service). Failover still
            // applies if the pinned service errors during the actual call.
            if (!string.IsNullOrEmpty(sessionId))
            {
                var hashIdx = StableHash(model, sessionId!) % tierList.Count;
                // A pinned service whose breaker is cooling makes EVERY request in
                // the session eat a full failure (up to the whole service timeout
                // for a hung upstream) before failover. Walk the ring from the hash
                // slot to the first available service — still deterministic per
                // session, but a broken pin no longer stalls the conversation.
                var pinnedIdx = hashIdx;
                for (var step = 0; step < tierList.Count; step++)
                {
                    var idx = (hashIdx + step) % tierList.Count;
                    if (_states.Get(tierList[idx].Item1.Id).IsAvailable(lb)) { pinnedIdx = idx; break; }
                }
                var pinned = tierList[pinnedIdx];
                tierList.RemoveAt(pinnedIdx);
                result.Add(pinned);
                result.AddRange(tierList.OrderByDescending(c => c.Item1.Weight));
                continue;
            }

            if (tierList.Count == 1)
            {
                result.AddRange(tierList);
                continue;
            }

            // --- FILTER: drop breaker-open (cooling) and capacity-exhausted services ---
            // Concurrency is filtered by comparing the live in-flight count against
            // the configured cap (non-destructive — the slot is only acquired when a
            // service is actually tried, in ChatAsync/StreamAsync). Rate buckets are
            // peeked non-destructively for the same reason.
            var eligible = new List<(ServiceEntity, ModelEntity)>(tierList.Count);
            foreach (var c in tierList)
            {
                var st = _states.Get(c.Item1.Id);
                if (!st.IsAvailable(lb)) continue;                     // breaker cooling
                if (lb.RateLimitEnabled)
                {
                    var lim = c.Item1.GetLimit();
                    if (lim.Concurrency > 0 && st.InFlight >= (int)lim.Concurrency) continue; // at cap
                    if (lim.Qps > 0 && !st.PeekQps(lim)) continue;     // QPS bucket empty
                    if (lim.Qpm > 0 && !st.PeekQpm(lim)) continue;     // QPM bucket empty
                }
                eligible.Add(c);
            }
            // If filtering emptied the tier, fall back to the full tier so we still
            // have failover candidates rather than a spurious "model not found".
            var usable = eligible.Count > 0 ? eligible : tierList;

            // --- SCORE: EWMA × (in-flight+1) ÷ weight, pick minimum; RR breaks ties ---
            var scores = new double[usable.Count];
            double best = double.MaxValue;
            var bestIdxs = new List<int>(usable.Count);
            for (int i = 0; i < usable.Count; i++)
            {
                scores[i] = _states.Get(usable[i].Item1.Id).Score(usable[i].Item1.Weight, lb);
                if (scores[i] < best - 1e-9) { best = scores[i]; bestIdxs.Clear(); bestIdxs.Add(i); }
                else if (Math.Abs(scores[i] - best) <= 1e-9) bestIdxs.Add(i);
            }
            int primaryIdx = -1;
            // --- STICKY: prefer the last service that SUCCEEDED for this model|tier
            // as long as its score is within StickyFactor× of the best. Switching
            // upstreams discards the provider-side prompt cache (slower TTFT, more
            // cost for agent clients that resend the whole conversation), so we
            // only move when the anchor is genuinely worse — slow, loaded, cooling
            // (filtered out of `usable` above) or at capacity. 1.0 disables.
            if (lb.StickyFactor > 1.0 && _lastPicked.TryGetValue($"{model}|{tier.Key}", out var lastId))
            {
                var anchorIdx = usable.FindIndex(c => c.Item1.Id == lastId);
                if (anchorIdx >= 0 && scores[anchorIdx] <= best * lb.StickyFactor)
                    primaryIdx = anchorIdx;
            }
            if (primaryIdx < 0)
            {
                if (bestIdxs.Count == 1) primaryIdx = bestIdxs[0];
                else
                {
                    // Exact tie (e.g. all cold at coldStart/weight): advance RR among the
                    // tied slots so a burst of identical scores rotates instead of pinning.
                    var n = _rrCounters.AddOrUpdate($"{model}|{tier.Key}", _ => 1, (_, old) => old + 1);
                    primaryIdx = bestIdxs[(n - 1) % bestIdxs.Count];
                }
            }

            var primary = usable[primaryIdx];
            usable.RemoveAt(primaryIdx);
            result.Add(primary);
            // fallbacks: weight desc
            result.AddRange(usable.OrderByDescending(c => c.Item1.Weight));
        }
        return result;
    }

    /// <summary>Route an embeddings request. Same candidate resolution and
    /// failover discipline as ChatAsync, filtered to models flagged
    /// SupportsEmbeddings and providers implementing IEmbeddingProvider.</summary>
    public async Task<EmbeddingResponse> EmbedAsync(EmbeddingRequest req, string clientModel, string apiKeyName, CancellationToken ct)
    {
        var candidates = ResolveCandidates(clientModel, sessionId: null, req.BillingGroupId, req.BillingUserId)
            .Where(c => c.Model.SupportsEmbeddings)
            .ToList();
        if (candidates.Count == 0)
            throw new ModelNotFoundException(clientModel);

        Exception? lastErr = null;
        var capacitySkipped = 0;
        foreach (var (svc, model) in candidates)
        {
            var st = _states.Get(svc.Id);
            var lim = svc.GetLimit();
            if (!st.TryEnter(lim, out var lease)) { capacitySkipped++; continue; }
            using var slot = lease;

            var provider = _registry.Create(svc);
            if (provider is not IEmbeddingProvider embedder)
            {
                continue;
            }

            // Same alias→upstream + redirect chain as chat.
            req.Model = model.ResolveUpstreamModel();
            var redirects = svc.GetModelRedirects();
            var maps = svc.GetModelMap();
            if (redirects.TryGetValue(req.Model, out var r)) req.Model = r;
            if (maps.TryGetValue(req.Model, out var m2)) req.Model = m2;

            var sw = StopwatchStart();
            var effTimeoutS = lim.TimeoutSeconds > 0 ? lim.TimeoutSeconds : _settings.RequestTimeoutDefaultS;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(effTimeoutS));
            try
            {
                var resp = await embedder.EmbedAsync(req, timeoutCts.Token);
                st.ObserveSample(ElapsedMs(sw), ReadLbConfig());
                st.OnSuccess();
                resp.Model = clientModel;
                var embLog = new UsageLogEntity
                {
                    UserId = req.BillingUserId,
                    ApiKeyId = req.BillingApiKeyId,
                    RequestId = req.TraceRequestId,
                    IdempotencyKey = req.BillingId,
                    RequestHash = req.BillingRequestHash,
                    Model = clientModel,
                    UpstreamModel = req.Model,
                    ProviderType = svc.ProviderType,
                    ServiceName = svc.Name,
                    ApiKeyName = apiKeyName,
                    PromptTokens = resp.Usage?.PromptTokens ?? 0,
                    TotalTokens = resp.Usage?.TotalTokens ?? resp.Usage?.PromptTokens ?? 0,
                    LatencyMs = ElapsedMs(sw),
                    Success = true,
                    StatusCode = "200",
                    PromptPreview = Trunc(
                        req.TokenInputCount > 0
                            ? $"[embeddings ×{req.TokenInputCount} token-inputs]"
                            : $"[embeddings ×{req.Input.Count}] {req.Input.FirstOrDefault() ?? ""}",
                        256),
                    ResponsePreview = $"[{resp.Data.Count} vectors]",
                };
                if (req.BillingUserId is not null)
                {
                    req.LastUsageLog = embLog;
                }
                else
                {
                    await _usage.RecordAsync(embLog);
                }
                _notifications?.Broadcast("service-state", new() { Service = svc.Name });
                return resp;
            }
            catch (Exception ex)
            {
                // Client cancelled (outer ct) — no breaker credit, no failover.
                bool cancelled = ex is OperationCanceledException && ct.IsCancellationRequested;
                lastErr = ex;
                var kind = Classify(ex);
                if (!cancelled)
                {
                    ApplyToBreaker(st, kind, ReadLbConfig());
                    _log.LogWarning(ex, "embeddings provider {Type} failed for {Model} ({Kind})", svc.ProviderType, req.Model, kind);
                }
                await _usage.RecordAsync(new UsageLogEntity
                {
                    UserId = req.BillingUserId,
                    ApiKeyId = req.BillingApiKeyId,
                    RequestId = req.TraceRequestId,
                    IdempotencyKey = req.BillingId,
                    RequestHash = req.BillingRequestHash,
                    Model = clientModel,
                    UpstreamModel = req.Model,
                    ProviderType = svc.ProviderType,
                    ServiceName = svc.Name,
                    ApiKeyName = apiKeyName,
                    LatencyMs = ElapsedMs(sw),
                    Success = false,
                    StatusCode = cancelled ? "499" : (ex is UpstreamException ue ? (int)ue.StatusCode : 500).ToString(),
                    BillingStatus = cancelled ? "cancelled" : "unbilled",
                    Error = ex.Message[..Math.Min(ex.Message.Length, 1000)],
                    PromptPreview = Trunc($"[embeddings ×{req.Input.Count}]", 256),
                });
                if (cancelled || kind == FailureKind.CallerError)
                    throw;
            }
        }
        throw lastErr ?? (capacitySkipped > 0
            ? new ServiceCapacityException(clientModel)
            : new ModelNotFoundException(clientModel));
    }

    public Task<RerankGatewayResult> RerankAsync(byte[] rawBody, GatewayMediaContext ctx, string apiKeyName, CancellationToken ct) =>
        ExecuteMediaAsync<IRerankProvider, RerankGatewayResult>(
            ctx, apiKeyName, m => m.SupportsRerank,
            async (prov, upModel, token) =>
            {
                var (body, pt, tt) = await prov.RerankAsync(rawBody, ctx.ClientModel, upModel, ctx.ExtraHeaders, token);
                return (new RerankGatewayResult(body, pt, tt), pt, 0, Math.Max(tt, pt), $"[{body.Length}B rerank]");
            }, ct);

    public Task<ImageGatewayResult> GenerateImageAsync(byte[] rawBody, GatewayMediaContext ctx, string apiKeyName, CancellationToken ct) =>
        ExecuteMediaAsync<IImageProvider, ImageGatewayResult>(
            ctx, apiKeyName, m => m.SupportsImageGen,
            async (prov, upModel, token) =>
            {
                var (body, usage, count) = await prov.GenerateImageAsync(rawBody, ctx.ClientModel, upModel, ctx.ExtraHeaders, token);
                return (new ImageGatewayResult(body, usage, count), usage?.PromptTokens ?? 0, usage?.CompletionTokens ?? 0, usage?.TotalTokens ?? 0, $"[{count} image(s)]");
            }, ct);

    public Task<ImageGatewayResult> MultipartImageAsync(string subPath, MultipartRelayPayload form, GatewayMediaContext ctx, string apiKeyName, CancellationToken ct) =>
        ExecuteMediaAsync<IImageProvider, ImageGatewayResult>(
            ctx, apiKeyName, m => m.SupportsImageGen,
            async (prov, upModel, token) =>
            {
                var (body, usage, count) = await prov.MultipartImageAsync(subPath, form, upModel, ctx.ExtraHeaders, token);
                return (new ImageGatewayResult(body, usage, count), usage?.PromptTokens ?? 0, usage?.CompletionTokens ?? 0, usage?.TotalTokens ?? 0, $"[{count} image(s)]");
            }, ct);

    public Task<AudioSpeechResult> SpeechAsync(byte[] rawBody, GatewayMediaContext ctx, string apiKeyName, CancellationToken ct) =>
        ExecuteMediaAsync<IAudioProvider, AudioSpeechResult>(
            ctx, apiKeyName, m => m.SupportsAudio,
            async (prov, upModel, token) =>
            {
                var (bytes, contentType, usage) = await prov.SpeechAsync(rawBody, ctx.ClientModel, upModel, ctx.ExtraHeaders, token);
                return (new AudioSpeechResult(bytes, contentType, usage), usage?.PromptTokens ?? 0, usage?.CompletionTokens ?? 0, usage?.TotalTokens ?? 0, $"[audio {bytes.Length}B]");
            }, ct);

    public Task<AudioTranscribeResult> TranscribeOrTranslateAsync(string subPath, MultipartRelayPayload form, GatewayMediaContext ctx, string apiKeyName, CancellationToken ct) =>
        ExecuteMediaAsync<IAudioProvider, AudioTranscribeResult>(
            ctx, apiKeyName, m => m.SupportsAudio,
            async (prov, upModel, token) =>
            {
                var (body, contentType, duration, usage) = await prov.TranscribeOrTranslateAsync(subPath, form, upModel, ctx.ExtraHeaders, token);
                return (new AudioTranscribeResult(body, contentType, duration, usage), usage?.PromptTokens ?? 0, usage?.CompletionTokens ?? 0, usage?.TotalTokens ?? 0, $"[{body.Length}B transcript]");
            }, ct);

    private async Task<TResult> ExecuteMediaAsync<TProvider, TResult>(
        GatewayMediaContext ctx,
        string apiKeyName,
        Func<ModelEntity, bool> modelPredicate,
        Func<TProvider, string, CancellationToken, Task<(TResult Result, int PromptTokens, int CompletionTokens, int TotalTokens, string RespPreview)>> invoke,
        CancellationToken ct) where TProvider : class, IProvider
    {
        var candidates = ResolveCandidates(ctx.ClientModel, sessionId: null, ctx.BillingGroupId, ctx.BillingUserId)
            .Where(c => modelPredicate(c.Model))
            .ToList();
        if (candidates.Count == 0)
            throw new ModelNotFoundException(ctx.ClientModel);

        Exception? lastErr = null;
        var capacitySkipped = 0;
        foreach (var (svc, model) in candidates)
        {
            var st = _states.Get(svc.Id);
            var lim = svc.GetLimit();
            if (!st.TryEnter(lim, out var lease)) { capacitySkipped++; continue; }
            using var slot = lease;

            var provider = _registry.Create(svc);
            if (provider is not TProvider typedProvider)
            {
                continue;
            }

            var upModel = model.ResolveUpstreamModel();
            var redirects = svc.GetModelRedirects();
            var maps = svc.GetModelMap();
            if (redirects.TryGetValue(upModel, out var r)) upModel = r;
            if (maps.TryGetValue(upModel, out var m2)) upModel = m2;

            var sw = StopwatchStart();
            var effTimeoutS = lim.TimeoutSeconds > 0 ? lim.TimeoutSeconds : _settings.RequestTimeoutDefaultS;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(effTimeoutS));
            try
            {
                var (res, pt, comp, tt, respPreview) = await invoke(typedProvider, upModel, timeoutCts.Token);
                st.ObserveSample(ElapsedMs(sw), ReadLbConfig());
                st.OnSuccess();
                var log = new UsageLogEntity
                {
                    UserId = ctx.BillingUserId,
                    ApiKeyId = ctx.BillingApiKeyId,
                    RequestId = ctx.TraceRequestId,
                    IdempotencyKey = ctx.BillingId,
                    RequestHash = ctx.BillingRequestHash,
                    Model = ctx.ClientModel,
                    UpstreamModel = upModel,
                    ProviderType = svc.ProviderType,
                    ServiceName = svc.Name,
                    ApiKeyName = apiKeyName,
                    PromptTokens = pt,
                    CompletionTokens = comp,
                    TotalTokens = tt > 0 ? tt : pt + comp,
                    LatencyMs = ElapsedMs(sw),
                    Success = true,
                    StatusCode = "200",
                    PromptPreview = Trunc(ctx.PromptPreview, 256),
                    ResponsePreview = respPreview,
                };
                if (ctx.BillingUserId is not null) ctx.LastUsageLog = log;
                else await _usage.RecordAsync(log);
                _notifications?.Broadcast("service-state", new() { Service = svc.Name });
                return res;
            }
            catch (Exception ex)
            {
                bool cancelled = ex is OperationCanceledException && ct.IsCancellationRequested;
                lastErr = ex;
                var kind = Classify(ex);
                if (!cancelled)
                {
                    ApplyToBreaker(st, kind, ReadLbConfig());
                    _log.LogWarning(ex, "media provider {Type} failed for {Model} ({Kind})", svc.ProviderType, upModel, kind);
                }
                await _usage.RecordAsync(new UsageLogEntity
                {
                    UserId = ctx.BillingUserId,
                    ApiKeyId = ctx.BillingApiKeyId,
                    RequestId = ctx.TraceRequestId,
                    IdempotencyKey = ctx.BillingId,
                    RequestHash = ctx.BillingRequestHash,
                    Model = ctx.ClientModel,
                    UpstreamModel = upModel,
                    ProviderType = svc.ProviderType,
                    ServiceName = svc.Name,
                    ApiKeyName = apiKeyName,
                    LatencyMs = ElapsedMs(sw),
                    Success = false,
                    StatusCode = cancelled ? "499" : (ex is UpstreamException ue ? (int)ue.StatusCode : 500).ToString(),
                    BillingStatus = cancelled ? "cancelled" : "unbilled",
                    Error = ex.Message[..Math.Min(ex.Message.Length, 1000)],
                    PromptPreview = Trunc(ctx.PromptPreview, 256),
                });
                if (cancelled || kind == FailureKind.CallerError)
                    throw;
            }
        }
        throw lastErr ?? (capacitySkipped > 0
            ? new ServiceCapacityException(ctx.ClientModel)
            : new ModelNotFoundException(ctx.ClientModel));
    }

    /// <summary>How a provider failure should be treated by the breaker AND the
    /// failover loop — one classification, two consumers, so they can't drift.</summary>
    private enum FailureKind
    {
        /// <summary>5xx / network error / timeout: counts toward opening the breaker, failover continues.</summary>
        Hard,
        /// <summary>429: soft de-weight (score penalty), failover continues.</summary>
        Soft429,
        /// <summary>401/403: THIS service's credentials/account aren't allowed for
        /// the resource (e.g. team_model_access_denied, invalid key). Not the
        /// client's fault, and not "this upstream is down" — so failover continues
        /// (a different account may have access) but it does NOT count toward the
        /// breaker (the account is fine for other models; breaking it would steer
        /// traffic away for no reason).</summary>
        AuthError,
        /// <summary>Other 4xx (e.g. 400 bad request): the caller's fault — no breaker
        /// signal, and NO failover (replaying a bad request burns every upstream).</summary>
        CallerError,
    }

    private static FailureKind Classify(Exception ex) => ex switch
    {
        UpstreamException ue when (int)ue.StatusCode == 429 => FailureKind.Soft429,
        UpstreamException ue when (int)ue.StatusCode is 401 or 403 => FailureKind.AuthError,
        UpstreamException ue when ue.IsServerError => FailureKind.Hard,
        UpstreamException => FailureKind.CallerError,
        _ => FailureKind.Hard,                       // network error / timeout / cancel
    };

    private static void ApplyToBreaker(ServiceRuntimeState st, FailureKind kind, LbConfig lb)
    {
        switch (kind)
        {
            case FailureKind.Soft429: st.OnSoft429(); break;
            case FailureKind.Hard: st.OnHardFailure(lb); break;
            // AuthError / CallerError: no health signal — neither means the upstream is sick.
        }
    }

    /// <summary>Stable, portable hash (no Math.Random / time) for session affinity.</summary>
    private static int StableHash(string model, string sessionId)
    {
        var bytes = Encoding.UTF8.GetBytes($"{model}|{sessionId}");
        var h = SHA256.HashData(bytes);
        // First 4 bytes as big-endian int32, masked non-negative (Math.Abs would
        // throw on int.MinValue).
        var raw = (uint)((h[0] << 24) | (h[1] << 16) | (h[2] << 8) | h[3]);
        return (int)(raw & 0x7FFFFFFF);
    }

    private static void ApplyRedirect(ChatRequest req, ServiceEntity svc, ModelEntity model)
    {
        // Per-service model name mapping: the client requested a unified alias
        // (e.g. "model-alias"); this service may serve it under a different real
        // upstream name (e.g. "model-name-A"). Resolve to the upstream name.
        // Then apply the service-level model_redirect/model_map (further alias
        // remapping) if configured.
        req.Model = model.ResolveUpstreamModel();

        var redirects = svc.GetModelRedirects();
        var maps = svc.GetModelMap();
        if (redirects.TryGetValue(req.Model, out var redirected))
            req.Model = redirected;
        if (maps.TryGetValue(req.Model, out var mapped))
            req.Model = mapped;
    }

    private static long StopwatchStart() => Stopwatch.GetTimestamp();
    private static long ElapsedMs(long start) =>
        (long)((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency);

    private static UsageLogEntity BuildLog(ServiceEntity svc, ModelEntity model,
        ChatRequest req, string apiKeyName, Usage? usage, long start,
        bool success, int status, string? error, long ttftMs = 0,
        string? responsePreview = null) => new()
    {
        UserId = req.BillingUserId,
        ApiKeyId = req.BillingApiKeyId,
        RequestId = req.TraceRequestId,
        IdempotencyKey = req.BillingId,
        RequestHash = req.BillingRequestHash,
        Model = req.ClientModel.Length > 0 ? req.ClientModel : req.Model,
        UpstreamModel = req.Model,
        ProviderType = svc.ProviderType,
        ServiceName = svc.Name,
        ApiKeyName = apiKeyName,
        PromptTokens = usage?.PromptTokens ?? 0,
        CompletionTokens = usage?.CompletionTokens ?? 0,
        TotalTokens = usage?.TotalTokens ?? 0,
        ReasoningTokens = usage?.ReasoningTokens ?? 0,
        CacheCreationTokens = usage?.CacheCreationInputTokens ?? 0,
        CacheReadTokens = usage?.CacheReadInputTokens ?? 0,
        CacheHit = (usage?.CacheReadInputTokens ?? 0) > 0,
        LatencyMs = ElapsedMs(start),
        TtftMs = ttftMs,
        Stream = req.Stream,
        Success = success,
        StatusCode = status.ToString(),
        BillingStatus = status == 499 ? "cancelled" : "unbilled",
        Error = error is null ? "" : error[..Math.Min(error.Length, 1000)],
        SessionId = req.SessionId ?? "",
        PromptPreview = Trunc(PromptText(req), 256),
        ResponsePreview = Trunc(responsePreview ?? "", 256),
    };

    private static string PromptText(ChatRequest req)
    {
        // Concatenate last user message text for a compact preview.
        for (int i = req.Messages.Count - 1; i >= 0; i--)
            if (req.Messages[i].Role == "user")
                return req.Messages[i].Content ?? "";
        return req.Messages.FirstOrDefault()?.Content ?? "";
    }

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n];
}

public class ModelNotFoundException : Exception
{
    public ModelNotFoundException(string model) : base($"model '{model}' not found or not enabled") { }
}

/// <summary>Every candidate service refused entry (concurrency/rate cap reached).
/// Endpoints map this to 503/429 — never 404, the model exists, the pool is full.</summary>
public class ServiceCapacityException : Exception
{
    public ServiceCapacityException(string model)
        : base($"all services for model '{model}' are at capacity (concurrency or rate limit reached); retry shortly") { }
}

/// <summary>The upstream sent its first chunk then went silent longer than the
/// configured stream idle timeout. Treated as a hard failure (breaker + log);
/// surfaced to the client as a mid-stream SSE error event.</summary>
public class UpstreamIdleTimeoutException : Exception
{
    public UpstreamIdleTimeoutException(int idleSeconds)
        : base($"upstream produced no data for {idleSeconds}s mid-stream (idle timeout)") { }
}

/// <summary>One dispatch decision (for /admin/dispatch-trace observability).</summary>
public record DispatchTrace(
    DateTime Timestamp,
    string Model,
    string SessionId,
    string ServiceName,
    int Priority,
    int Weight,
    bool Success);
