using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using YuSwitch.Data;
using YuSwitch.Data.Entities;

namespace YuSwitch.Services;

/// <summary>
/// Writes usage logs asynchronously (fire-and-forget into a channel, drained
/// by a background worker) so the response path isn't blocked.
/// </summary>
public class UsageService : IDisposable
{
    private readonly IDbContextFactory<AppDbContext> _dbf;
    private readonly ILogger<UsageService> _log;
    private readonly AppSettingsService _settings;
    private readonly Channel<UsageLogEntity> _ch;
    private readonly Task _drainTask;
    private readonly RealtimeNotificationService? _notifications;
    private readonly System.Threading.Timer _retentionTimer;
    private int _cleanupRunning; // Interlocked guard against overlapping cleanups

    public UsageService(IDbContextFactory<AppDbContext> dbf, ILogger<UsageService> log,
        AppSettingsService settings, RealtimeNotificationService? notifications = null)
    {
        _dbf = dbf; _log = log; _settings = settings;
        _notifications = notifications;
        // Apply asynchronous backpressure if SQLite falls behind. Charged
        // requests bypass this queue and commit with the debit itself.
        _ch = Channel.CreateBounded<UsageLogEntity>(new BoundedChannelOptions(10_000)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });
        _drainTask = Task.Run(DrainAsync);

        // Retention cleanup: first sweep shortly after startup, then hourly.
        // The retention window is re-read from AppSettingsService on each run,
        // so a saved change takes effect at the next tick without a restart.
        _retentionTimer = new System.Threading.Timer(_ => CleanupTick(), null,
            TimeSpan.FromMinutes(5), TimeSpan.FromHours(1));
    }

    public void Dispose()
    {
        _retentionTimer.Dispose();
        // Flush on shutdown: complete the channel and give the drainer a
        // bounded window to persist the queued logs (best effort — exit
        // must not hang on a wedged DB).
        _ch.Writer.TryComplete();
        try { _drainTask.Wait(TimeSpan.FromSeconds(5)); }
        catch { /* drainer faulted on shutdown — nothing more to do */ }
        GC.SuppressFinalize(this);
    }

    private async void CleanupTick()
    {
        if (Interlocked.CompareExchange(ref _cleanupRunning, 1, 0) != 0)
            return; // a previous sweep is still running — skip this tick
        try
        {
            await CleanupOldLogsAsync();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "usage-log retention cleanup failed");
        }
        finally
        {
            Interlocked.Exchange(ref _cleanupRunning, 0);
        }
    }

    /// <summary>Deletes usage logs older than the configured retention window.
    /// Public so it can also be invoked on-demand (e.g. admin action).</summary>
    public async Task CleanupOldLogsAsync(CancellationToken ct = default)
    {
        var days = _settings.UsageLogRetentionDays;
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var cutoff = DateTime.Now.AddDays(-days);
        var deleted = await db.UsageLogs
            .Where(l => l.Timestamp < cutoff)
            .ExecuteDeleteAsync(ct);
        if (deleted > 0)
            _log.LogInformation("retention cleanup deleted {N} usage-log rows older than {Days}d", deleted, days);
    }

    public ValueTask RecordAsync(UsageLogEntity entry) => _ch.Writer.WriteAsync(entry);

    public void Notify(UsageLogEntity entry)
    {
        // Notify with context for smart filtering, and ride the full row
        // along so live views can prepend it without a re-query.
        var context = new NotificationContext
        {
            Model = entry.Model,
            Service = entry.ServiceName,
            Provider = entry.ProviderType,
            NewLogs = new List<NewLogItem> { ToItem(entry) }
        };
        _notifications?.Broadcast("new-log", context);
    }

    private static NewLogItem ToItem(UsageLogEntity e) => new(
        e.Timestamp, e.ApiKeyName, e.Model, e.UpstreamModel, e.ProviderType, e.ServiceName,
        e.Success, e.StatusCode, e.PromptTokens, e.CompletionTokens, e.TotalTokens,
        e.ReasoningTokens, e.CacheCreationTokens, e.CacheReadTokens, e.CacheHit,
        e.LatencyMs, e.TtftMs, e.Stream, e.PromptPreview, e.ResponsePreview, e.Error,
        e.Cost, e.BillingStatus, e.BaseCost, e.UpstreamCost, e.RateMultiplier, e.GroupName, e.BillingType, e.Id);

    private async Task DrainAsync()
    {
        var batch = new List<UsageLogEntity>(128);
        while (await _ch.Reader.WaitToReadAsync())
        {
            batch.Clear();
            while (batch.Count < 128 && _ch.Reader.TryRead(out var entry))
                batch.Add(entry);

            // Only unbilled attempts enter the channel. An upstream error and
            // its successful retry must remain separate even with the same key.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await using var db = await _dbf.CreateDbContextAsync();
                    db.UsageLogs.AddRange(batch);
                    await db.SaveChangesAsync();
                    break;
                }
                catch (Exception ex) when (attempt < 3)
                {
                    _log.LogWarning(ex, "Retrying {Count} usage logs", batch.Count);
                    await Task.Delay(100 << attempt);
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Failed to persist {Count} usage logs after retries", batch.Count);
                    batch.Clear();
                    break;
                }
            }
            foreach (var entry in batch) Notify(entry);
        }
    }

    /// <summary>Recent usage stats for the dashboard, optionally filtered.</summary>
    public async Task<UsageStats> GetStatsAsync(int hours = 24, string? model = null,
        string? service = null, string? provider = null, CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var since = DateTime.Now.AddHours(-hours);
        var q = Filtered(db, since, model, service, provider);

        // Server-side aggregation: one grouped scalar query + one GROUP BY per
        // breakdown dimension, instead of materializing every row of the
        // window into memory twice (stats + hourly) per dashboard load.
        var agg = await q.GroupBy(_ => 1).Select(g => new
        {
            Total = g.Count(),
            Success = g.Sum(l => l.Success ? 1 : 0),
            PromptTokens = g.Sum(l => (long)l.PromptTokens),
            CompletionTokens = g.Sum(l => (long)l.CompletionTokens),
            TotalTokens = g.Sum(l => (long)l.TotalTokens),
            ReasoningTokens = g.Sum(l => (long)l.ReasoningTokens),
            CacheCreationTokens = g.Sum(l => (long)l.CacheCreationTokens),
            CacheReadTokens = g.Sum(l => (long)l.CacheReadTokens),
            CacheHitCount = g.Sum(l => l.CacheHit ? 1 : 0),
            AvgLatency = g.Average(l => (double)l.LatencyMs),
            // AVG skips NULLs → averages over rows with a real TTFT only.
            AvgTtft = g.Average(l => l.TtftMs > 0 ? (double?)l.TtftMs : null),
            TotalCost = g.Sum(l => l.Cost),
            BaseCost = g.Sum(l => l.BaseCost),
            UpstreamCost = g.Sum(l => l.UpstreamCost),
            ChargedCount = g.Sum(l => l.BillingStatus == "charged" ? 1 : 0),
        }).FirstOrDefaultAsync(ct);

        var byModel = await Breakdown(q.GroupBy(l => l.Model), ct);
        var byProvider = await Breakdown(q.GroupBy(l => l.ProviderType), ct);
        var byService = await Breakdown(q.GroupBy(l => l.ServiceName), ct);
        var byApiKey = await Breakdown(q.GroupBy(l => l.ApiKeyName), ct);

        return new UsageStats(
            Total: agg?.Total ?? 0,
            Success: agg?.Success ?? 0,
            Failed: (agg?.Total ?? 0) - (agg?.Success ?? 0),
            PromptTokens: agg?.PromptTokens ?? 0,
            CompletionTokens: agg?.CompletionTokens ?? 0,
            TotalTokens: agg?.TotalTokens ?? 0,
            ReasoningTokens: agg?.ReasoningTokens ?? 0,
            CacheCreationTokens: agg?.CacheCreationTokens ?? 0,
            CacheReadTokens: agg?.CacheReadTokens ?? 0,
            CacheHitCount: agg?.CacheHitCount ?? 0,
            AvgLatencyMs: agg is null ? 0 : (long)Math.Round(agg.AvgLatency),
            AvgTtftMs: agg?.AvgTtft is { } t ? (long)Math.Round(t) : 0,
            ByModel: byModel,
            ByProvider: byProvider,
            ByService: byService)
        {
            ByApiKey = byApiKey,
            TotalCost = agg?.TotalCost ?? 0,
            BaseCost = agg?.BaseCost ?? 0,
            UpstreamCost = agg?.UpstreamCost ?? 0,
            ChargedCount = agg?.ChargedCount ?? 0,
        };
    }

    private static async Task<Dictionary<string, int>> Breakdown(
        IQueryable<IGrouping<string, UsageLogEntity>> grouped, CancellationToken ct) =>
        (await grouped.Select(g => new { g.Key, C = g.Count() }).ToListAsync(ct))
            .ToDictionary(x => x.Key, x => x.C);

    /// <summary>Per-hour request/token buckets for the dashboard trend chart.
    /// Returns exactly <paramref name="hours"/> buckets ending at the current hour,
    /// including empty ones so the chart has a continuous time axis.</summary>
    public async Task<List<HourlyBucket>> GetHourlyAsync(int hours = 24, string? model = null,
        string? service = null, string? provider = null, CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var now = DateTime.Now;
        var end = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
        var start = end.AddHours(-(hours - 1));
        // Aggregate in SQLite. A month of traffic must not allocate one object
        // per request each time a chart refreshes.
        var groups = await Filtered(db, start, model, service, provider)
            .GroupBy(l => new { Day = l.Timestamp.Date, l.Timestamp.Hour })
            .Select(g => new
            {
                g.Key.Day,
                g.Key.Hour,
                Success = g.Count(x => x.Success),
                Failed = g.Count(x => !x.Success),
                TotalTokens = g.Sum(x => (long)x.TotalTokens)
            })
            .ToListAsync(ct);
        var byHour = groups.ToDictionary(g => g.Day.AddHours(g.Hour));

        var buckets = new List<HourlyBucket>(hours);
        for (var h = start; h <= end; h = h.AddHours(1))
        {
            byHour.TryGetValue(h, out var hl);
            buckets.Add(new HourlyBucket(
                Hour: h.ToString("HH:00"),
                Success: hl?.Success ?? 0,
                Failed: hl?.Failed ?? 0,
                TotalTokens: hl?.TotalTokens ?? 0));
        }
        return buckets;
    }

    /// <summary>Distinct model/service/provider names present in the logs, for
    /// populating filter dropdowns.</summary>
    public async Task<FilterOptions> GetFilterOptionsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var logs = db.UsageLogs.AsNoTracking();
        return new FilterOptions(
            await logs.Select(l => l.Model).Distinct().OrderBy(x => x).ToListAsync(ct),
            await logs.Select(l => l.ServiceName).Distinct().OrderBy(x => x).ToListAsync(ct),
            await logs.Select(l => l.ProviderType).Distinct().OrderBy(x => x).ToListAsync(ct));
    }

    private static IQueryable<UsageLogEntity> Filtered(AppDbContext db, DateTime since,
        string? model, string? service, string? provider)
    {
        var q = db.UsageLogs.AsNoTracking().Where(l => l.Timestamp >= since);
        if (!string.IsNullOrWhiteSpace(model)) q = q.Where(l => l.Model == model);
        if (!string.IsNullOrWhiteSpace(service)) q = q.Where(l => l.ServiceName == service);
        if (!string.IsNullOrWhiteSpace(provider)) q = q.Where(l => l.ProviderType == provider);
        return q;
    }
}

public record FilterOptions(List<string> Models, List<string> Services, List<string> Providers);

public record HourlyBucket(string Hour, int Success, int Failed, long TotalTokens);

public record UsageStats(
    int Total, int Success, int Failed,
    long PromptTokens, long CompletionTokens, long TotalTokens,
    long ReasoningTokens, long CacheCreationTokens, long CacheReadTokens, int CacheHitCount,
    long AvgLatencyMs, long AvgTtftMs,
    Dictionary<string, int> ByModel, Dictionary<string, int> ByProvider, Dictionary<string, int> ByService)
{
    /// <summary>Request counts per API key (grouped by ApiKeyName). Non-positional
    /// so the dashboard fallback constructor <c>new UsageStats(0, ...)</c> keeps
    /// compiling; set via object initializer in GetStatsAsync.</summary>
    public Dictionary<string, int> ByApiKey { get; init; } = new();
    public long TotalCost { get; init; }
    public long BaseCost { get; init; }
    public long UpstreamCost { get; init; }
    public int ChargedCount { get; init; }
}
