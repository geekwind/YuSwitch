using System.Collections.Concurrent;

namespace YuSwitch.Services;

/// <summary>
/// A single usage-log row riding along with a "new-log" notification. Carries
/// everything the log list needs to render the row, so live views can prepend
/// it without a follow-up query. Field set mirrors the admin call-logs
/// projection (AdminEndpoints.GetCallLogs).
/// </summary>
public record NewLogItem(
    DateTime Timestamp, string ApiKey, string Model, string UpstreamModel,
    string Provider, string Service, bool Success, string StatusCode,
    int PromptTokens, int CompletionTokens, int TotalTokens, int ReasoningTokens,
    int CacheCreationTokens, int CacheReadTokens, bool CacheHit,
    long LatencyMs, long TtftMs, bool Stream,
    string PromptPreview, string ResponsePreview, string Error,
    long Cost = 0, string BillingStatus = "unbilled",
    long BaseCost = 0, long UpstreamCost = 0, decimal RateMultiplier = 1.0m,
    string GroupName = "", string BillingType = "", long Id = 0);

/// <summary>
/// Notification context that carries optional metadata about the event.
/// Allows pages to make intelligent decisions about whether to refresh.
/// </summary>
public class NotificationContext
{
    public string? Model { get; set; }
    public string? Service { get; set; }
    public string? Provider { get; set; }
    public Dictionary<string, string>? Metadata { get; set; }

    /// <summary>Rows that arrived during the debounce window (oldest → newest).
    /// Set on flushed "new-log" notifications; null for signal-only events.</summary>
    public List<NewLogItem>? NewLogs { get; set; }
}

/// <summary>
/// Enhanced real-time notification service with smart filtering capabilities
/// and cross-tab synchronization.
/// </summary>
public class RealtimeNotificationService
{
    private readonly ILogger<RealtimeNotificationService>? _log;

    public RealtimeNotificationService(ILogger<RealtimeNotificationService>? log = null) => _log = log;

    private readonly ConcurrentDictionary<string, HashSet<string>> _subscriptions = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, Action<NotificationContext?>>> _callbacks = new();
    private readonly ConcurrentDictionary<string, DateTime> _lastBroadcastTime = new();
    // Debounce state: at most ONE delayed flush task per message type. Late
    // broadcasts within the window just move _lastBroadcastTime and enqueue
    // their context — no per-call Timer allocation/disposal on the hot path.
    private readonly ConcurrentDictionary<string, byte> _flushPending = new();
    // Contexts queued during the current window. A queue (not a single slot):
    // flushed payloads must carry EVERY row that arrived, not just the last one
    // — live views prepend them one by one.
    private readonly ConcurrentDictionary<string, ConcurrentQueue<NotificationContext?>> _pendingBatch = new();

    private const int DefaultDebounceMs = 500;

    // A browser can have several live circuits. Do not share a setting across browsers.
    private sealed class LogTabs
    {
        public bool AutoRefresh { get; set; } = true;
        public Dictionary<string, Action<bool>> Listeners { get; } = new();
    }

    private readonly Dictionary<string, LogTabs> _logTabs = new();
    private readonly Dictionary<string, string> _tabBrowsers = new();

    public bool RegisterLogTab(string connectionId, string browserId, Action<bool> onChanged)
    {
        lock (_logTabs)
        {
            RemoveLogTab(connectionId);
            if (!_logTabs.TryGetValue(browserId, out var tabs))
                _logTabs[browserId] = tabs = new();
            tabs.Listeners[connectionId] = onChanged;
            _tabBrowsers[connectionId] = browserId;
            return tabs.AutoRefresh;
        }
    }

    private void RemoveLogTab(string connectionId)
    {
        if (!_tabBrowsers.Remove(connectionId, out var browserId)) return;
        var tabs = _logTabs[browserId];
        tabs.Listeners.Remove(connectionId);
        if (tabs.Listeners.Count == 0) _logTabs.Remove(browserId);
    }

    public void SetLogAutoRefresh(string connectionId, bool enabled)
    {
        Action<bool>[] listeners;
        lock (_logTabs)
        {
            if (!_tabBrowsers.TryGetValue(connectionId, out var browserId)) return;
            var tabs = _logTabs[browserId];
            tabs.AutoRefresh = enabled;
            listeners = tabs.Listeners.Where(pair => pair.Key != connectionId)
                .Select(pair => pair.Value).ToArray();
        }
        foreach (var listener in listeners)
        {
            try { listener(enabled); }
            catch (Exception ex) { _log?.LogWarning(ex, "Log tab sync failed"); }
        }
    }

    public void Subscribe(string connectionId, string messageType, Action<NotificationContext?>? callback = null)
    {
        if (string.IsNullOrEmpty(connectionId) || string.IsNullOrEmpty(messageType))
            return;

        _subscriptions.AddOrUpdate(connectionId,
            new HashSet<string> { messageType },
            (key, existing) =>
            {
                lock (existing) { existing.Add(messageType); }
                return existing;
            });

        if (callback != null)
        {
            _callbacks.AddOrUpdate(messageType,
                new ConcurrentDictionary<string, Action<NotificationContext?>>(StringComparer.Ordinal),
                (key, existing) => existing);

            _callbacks[messageType].AddOrUpdate(connectionId, callback, (k, v) => callback);
        }
    }

    public void Unsubscribe(string connectionId, string messageType)
    {
        if (string.IsNullOrEmpty(connectionId))
            return;

        if (_subscriptions.TryGetValue(connectionId, out var types))
        {
            lock (types) { types.Remove(messageType); }
        }

        if (!string.IsNullOrEmpty(messageType) && _callbacks.TryGetValue(messageType, out var cbs))
        {
            cbs.TryRemove(connectionId, out _);
        }
    }

    public void UnsubscribeAll(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
            return;

        if (_subscriptions.TryRemove(connectionId, out var types))
        {
            lock (types)
            {
                foreach (var messageType in types)
                {
                    if (_callbacks.TryGetValue(messageType, out var cbs))
                    {
                        cbs.TryRemove(connectionId, out _);
                    }
                }
            }
        }

        // Also clean up cross-tab sync registration
        lock (_logTabs) RemoveLogTab(connectionId);
    }

    /// <summary>
    /// Broadcast with context for smart filtering. Debounced per message type:
    /// bursts collapse into a single flush carrying every context queued during
    /// the window (see <see cref="MergeBatch"/>).
    /// </summary>
    public void Broadcast(string messageType, NotificationContext? context = null, int debounceMs = DefaultDebounceMs)
    {
        if (string.IsNullOrEmpty(messageType))
            return;

        _lastBroadcastTime[messageType] = DateTime.UtcNow;
        _pendingBatch.GetOrAdd(messageType, _ => new ConcurrentQueue<NotificationContext?>()).Enqueue(context);

        // A flush task is already waiting for this type — it will pick up the
        // updated time/queue above. Only the first broadcast in a window
        // schedules one.
        if (!_flushPending.TryAdd(messageType, 0))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(debounceMs);
                    var last = _lastBroadcastTime.TryGetValue(messageType, out var t) ? t : DateTime.MinValue;
                    if ((DateTime.UtcNow - last).TotalMilliseconds >= debounceMs - 50)
                        break;
                }
                // Clear the gate BEFORE draining: a broadcast landing in between
                // then schedules a fresh flush instead of assuming this one
                // covers it, so a late context can never be stranded.
                _flushPending.TryRemove(messageType, out _);
                _pendingBatch.TryRemove(messageType, out var queue);
                var merged = MergeBatch(queue);
                if (merged is not null)
                    InvokeCallbacks(messageType, merged);
            }
            finally
            {
                _flushPending.TryRemove(messageType, out _);
            }
        });
    }

    /// <summary>
    /// Upper bound on rows carried by one flushed batch. A sustained burst can't
    /// grow the payload without limit; the oldest rows are dropped because live
    /// views only ever prepend the newest ones.
    /// </summary>
    private const int MaxBatchLogs = 500;

    /// <summary>
    /// Collapse the contexts queued during a debounce window into one. Scalar
    /// fields come from the newest context (existing consumers read them as
    /// "what just happened"), while NewLogs is the concatenation of every
    /// window entry in arrival order.
    /// </summary>
    private static NotificationContext? MergeBatch(ConcurrentQueue<NotificationContext?>? queue)
    {
        if (queue is null || queue.IsEmpty)
            return null;

        var queued = queue.ToArray();
        var latest = queued.LastOrDefault(c => c is not null);

        List<NewLogItem>? logs = null;
        foreach (var c in queued)
        {
            if (c?.NewLogs is { Count: > 0 } items)
                (logs ??= new()).AddRange(items);
        }

        if (logs is not null && logs.Count > MaxBatchLogs)
            logs.RemoveRange(0, logs.Count - MaxBatchLogs);

        if (latest is null)
            return logs is null ? null : new NotificationContext { NewLogs = logs };

        if (logs is not null)
            latest.NewLogs = logs;
        return latest;
    }

    /// <summary>
    /// Broadcast immediately with context (no debouncing).
    /// </summary>
    public void BroadcastImmediate(string messageType, NotificationContext? context = null)
    {
        if (string.IsNullOrEmpty(messageType))
            return;
        InvokeCallbacks(messageType, context);
    }

    private void InvokeCallbacks(string messageType, NotificationContext? context)
    {
        if (_callbacks.TryGetValue(messageType, out var callbacks))
        {
            foreach (var cb in callbacks)
            {
                try
                {
                    cb.Value?.Invoke(context);
                }
                catch (Exception ex)
                {
                    _log?.LogWarning(ex, "Notification callback error");
                }
            }
        }
    }

    public bool IsSubscribed(string connectionId, string messageType)
    {
        if (string.IsNullOrEmpty(connectionId) || string.IsNullOrEmpty(messageType))
            return false;

        return _subscriptions.TryGetValue(connectionId, out var types) &&
               types.Contains(messageType);
    }

    public int SubscriberCount(string messageType)
    {
        if (string.IsNullOrEmpty(messageType))
            return 0;

        return _subscriptions.Values.Count(types =>
        {
            lock (types) { return types.Contains(messageType); }
        });
    }

    public DateTime? GetLastBroadcastTime(string messageType)
    {
        if (string.IsNullOrEmpty(messageType))
            return null;

        return _lastBroadcastTime.TryGetValue(messageType, out var time) ? time : null;
    }

    /// <summary>
    /// Get all message types and their subscriber counts (for admin/debug page).
    /// </summary>
    public Dictionary<string, int> GetAllSubscriberCounts()
    {
        var result = new Dictionary<string, int>();
        foreach (var cb in _callbacks)
        {
            result[cb.Key] = cb.Value.Count;
        }
        return result;
    }

    public Dictionary<string, int> GetLogTabCounts()
    {
        lock (_logTabs)
        {
            // Only counts are needed by the monitoring page. Keep the storage IDs private.
            return _logTabs.Values.Select((tabs, i) => (Name: $"浏览器 {i + 1}", Count: tabs.Listeners.Count))
                .ToDictionary(x => x.Name, x => x.Count);
        }
    }
}
