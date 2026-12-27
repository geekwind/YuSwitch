using System.Globalization;

namespace YuSwitch.Services;

/// <summary>
/// Consistent number formatting for the UI. Counts/latency use locale
/// thousands separators; token volumes use a compact k/M/亿 shorthand.
/// </summary>
public static class UiFormat
{
    /// <summary>Plain thousands-separated integer: 1234567 → "1,234,567".</summary>
    public static string N(long n) => n.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>Compact token volume using international K / M / B / T suffixes:
    /// 1500 → "1.5K", 179933922 → "179.93M", 1800000000 → "1.8B".</summary>
    public static string Tokens(long n)
    {
        var sign = n < 0 ? "-" : "";
        var abs = n == long.MinValue ? long.MaxValue : Math.Abs(n);
        return abs switch
        {
            >= 1_000_000_000_000L => $"{sign}{(abs / 1_000_000_000_000.0).ToString("#,##0.##", CultureInfo.InvariantCulture)}T",
            >= 1_000_000_000L => $"{sign}{(abs / 1_000_000_000.0).ToString("#,##0.##", CultureInfo.InvariantCulture)}B",
            >= 1_000_000L => $"{sign}{(abs / 1_000_000.0).ToString("#,##0.##", CultureInfo.InvariantCulture)}M",
            >= 1_000L => $"{sign}{(abs / 1_000.0).ToString("#,##0.##", CultureInfo.InvariantCulture)}K",
            _ => n.ToString("N0", CultureInfo.InvariantCulture),
        };
    }

    /// <summary>Format any decimal with thousands separators (e.g. 12345.67 → "12,345.67").</summary>
    public static string Dec(decimal value, int minDecimals = 0, int maxDecimals = 4) =>
        BillingPrecision.FormatDecimal(value, minDecimals, maxDecimals);

    /// <summary>Latency in ms with thousands separator + unit.</summary>
    public static string Ms(long ms) => $"{ms.ToString("N0", CultureInfo.InvariantCulture)} ms";

    /// <summary>Duration for table cells: &lt;1s → "850 ms", else seconds "1,234.7 s".</summary>
    public static string Sec(long ms) => ms < 1000
        ? $"{ms.ToString("N0", CultureInfo.InvariantCulture)} ms"
        : $"{(ms / 1000.0).ToString("#,##0.#", CultureInfo.InvariantCulture)} s";

    /// <summary>Format integer minor currency units (cents/分) as decimal, e.g. 1050 → "10.50".</summary>
    public static string Cents(long cents) => (cents / 100m).ToString("N2", CultureInfo.InvariantCulture);

    /// <summary>Format atomic 1e-10 CNY units as RMB yuan (e.g. ¥12.34 or ¥0.000125).</summary>
    public static string Yuan(long atomic, int minDecimals = 2, int maxDecimals = 6) =>
        BillingPrecision.FormatCny(atomic, minDecimals, maxDecimals);

    /// <summary>Format atomic 1e-10 CNY units as USD equivalent (e.g. $1.71 or $0.000017).</summary>
    public static string Usd(long atomic, decimal usdToCnyRate, int minDecimals = 2, int maxDecimals = 6) =>
        BillingPrecision.FormatUsd(atomic, usdToCnyRate, minDecimals, maxDecimals);
}
