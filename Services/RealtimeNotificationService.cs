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

    /// <summary>Reload persisted data after overflow or reconnection.</summary>
    public bool RequiresReload { get; set; }
    /// <summary>Rows from the current notification window, oldest first.</summary>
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

    private readonly Dictionary<string, HashSet<string>> _subscriptions = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, Action<NotificationContext?>>> _callbacks = new();
    private readonly ConcurrentDictionary<string, DateTime> _lastBroadcastTime = new();
    // Fixed windows keep updating live pages even when requests never pause.
    // Only UI payloads are capped. On overflow subscribers re-query persisted rows.
    private const int MaxBatchLogs = 500;
    private readonly Dictionary<string, NotificationContext> _pending = new();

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

        lock (_subscriptions)
        {
            if (!_subscriptions.TryGetValue(connectionId, out var types))
                _subscriptions[connectionId] = types = new();
            types.Add(messageType);
            if (callback != null)
                _callbacks.GetOrAdd(messageType, _ => new(StringComparer.Ordinal))[connectionId] = callback;
        }
    }

    public void Unsubscribe(string connectionId, string messageType)
    {
        if (string.IsNullOrEmpty(connectionId) || string.IsNullOrEmpty(messageType)) return;
        lock (_subscriptions)
        {
            if (_subscriptions.TryGetValue(connectionId, out var types))
            {
                types.Remove(messageType);
                if (types.Count == 0) _subscriptions.Remove(connectionId);
            }
            if (_callbacks.TryGetValue(messageType, out var callbacks))
                callbacks.TryRemove(connectionId, out _);
        }
    }

    public void UnsubscribeAll(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId)) return;
        lock (_subscriptions)
        {
            if (_subscriptions.Remove(connectionId, out var types))
                foreach (var type in types)
                    if (_callbacks.TryGetValue(type, out var callbacks))
                        callbacks.TryRemove(connectionId, out _);
        }

        // Also clean up cross-tab sync registration
        lock (_logTabs) RemoveLogTab(connectionId);
    }

    public void Broadcast(string messageType, NotificationContext? context = null, int debounceMs = DefaultDebounceMs)
    {
        if (string.IsNullOrEmpty(messageType)) return;

        _lastBroadcastTime[messageType] = DateTime.UtcNow;
        if (!_callbacks.TryGetValue(messageType, out var callbacks) || callbacks.IsEmpty) return;

        bool schedule;
        lock (_pending)
        {
            schedule = !_pending.TryGetValue(messageType, out var batch);
            if (batch is null) _pending[messageType] = batch = new();
            if (context is not null)
            {
                batch.Model = context.Model;
                batch.Service = context.Service;
                batch.Provider = context.Provider;
                batch.Metadata = context.Metadata;
                if (context.NewLogs is { Count: > 0 } rows && !batch.RequiresReload)
                {
                    if (rows.Count > MaxBatchLogs - (batch.NewLogs?.Count ?? 0))
                    {
                        batch.NewLogs = null;
                        batch.RequiresReload = true;
                    }
                    else (batch.NewLogs ??= new()).AddRange(rows);
                }
            }
        }
        if (schedule) _ = FlushAsync(messageType, debounceMs);
    }

    private async Task FlushAsync(string messageType, int delay)
    {
        await Task.Delay(Math.Max(0, delay)).ConfigureAwait(false);
        NotificationContext batch;
        lock (_pending)
        {
            batch = _pending[messageType];
            _pending.Remove(messageType);
        }
        InvokeCallbacks(messageType, batch);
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

        lock (_subscriptions)
            return _subscriptions.TryGetValue(connectionId, out var types) && types.Contains(messageType);
    }

    public int SubscriberCount(string messageType)
    {
        if (string.IsNullOrEmpty(messageType))
            return 0;

        lock (_subscriptions)
            return _subscriptions.Values.Count(types => types.Contains(messageType));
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
