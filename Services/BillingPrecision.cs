using System.Globalization;

namespace YuSwitch.Services;

/// <summary>
/// Fixed-point 10-decimal monetary precision matching sub2api's decimal(20,10)
/// while keeping SQLite column types as exact 64-bit integers (1 unit = 1e-10 CNY).
/// Range: up to ~922,337,203 CNY per account with zero floating-point drift.
/// </summary>
public static class BillingPrecision
{
    /// <summary>1.0000000000 CNY = 10,000,000,000 atomic units (10 decimal places).</summary>
    public const decimal Scale = 10_000_000_000m;

    /// <summary>Legacy v1 unit was 1 cent (0.01 CNY), so 1 v1 unit = 10^8 v2 units.</summary>
    public const long LegacyCentToAtomicFactor = 100_000_000L;

    public const decimal DefaultUsdToCnyRate = 7.20m;

    public static long ToAtomicCny(decimal cny) =>
        (long)decimal.Round(cny * Scale, 0, MidpointRounding.AwayFromZero);

    public static long? TryConvertToAtomic(decimal amount, string? currency = null, decimal rate = DefaultUsdToCnyRate)
    {
        try { return ToAtomicCny(ConvertCurrencyAmount(amount, currency, rate)); }
        catch (OverflowException) { return null; }
    }

    public static long? ToAtomicCnyNullable(decimal? cny) =>
        cny is { } v && v > 0 ? ToAtomicCny(v) : null;

    public static decimal ToCny(long atomic) => atomic / Scale;

    public static decimal ToUsd(long atomic, decimal usdToCnyRate)
    {
        var rate = usdToCnyRate > 0 ? usdToCnyRate : DefaultUsdToCnyRate;
        return decimal.Round((atomic / Scale) / rate, 10, MidpointRounding.AwayFromZero);
    }

    public static decimal ConvertCurrencyAmount(decimal amount, string? fromCurrency, decimal usdToCnyRate)
    {
        if (string.Equals(fromCurrency?.Trim(), "USD", StringComparison.OrdinalIgnoreCase))
        {
            var rate = usdToCnyRate > 0 ? usdToCnyRate : DefaultUsdToCnyRate;
            return amount * rate;
        }
        return amount;
    }

    public static string FormatDecimal(decimal value, int minDecimals = 2, int maxDecimals = 10)
    {
        var rounded = decimal.Round(value, maxDecimals, MidpointRounding.AwayFromZero);
        var s = rounded.ToString($"#,##0.{new string('#', maxDecimals)}", CultureInfo.InvariantCulture);
        var dot = s.IndexOf('.');
        if (dot < 0)
            return minDecimals > 0 ? s + "." + new string('0', minDecimals) : s;
        var fracLen = s.Length - dot - 1;
        if (fracLen < minDecimals)
            s += new string('0', minDecimals - fracLen);
        return s;
    }

    public static string FormatCny(long atomic, int minDecimals = 2, int maxDecimals = 6)
    {
        var cny = ToCny(atomic);
        if (cny != 0m && Math.Abs(cny) < 0.0001m && maxDecimals < 10)
            maxDecimals = 10;
        var sign = cny < 0 ? "-" : "";
        return $"{sign}¥{FormatDecimal(Math.Abs(cny), minDecimals, maxDecimals)}";
    }

    public static string FormatUsd(long atomic, decimal usdToCnyRate, int minDecimals = 2, int maxDecimals = 6)
    {
        var usd = ToUsd(atomic, usdToCnyRate);
        if (usd != 0m && Math.Abs(usd) < 0.0001m && maxDecimals < 10)
            maxDecimals = 10;
        var sign = usd < 0 ? "-" : "";
        return $"{sign}${FormatDecimal(Math.Abs(usd), minDecimals, maxDecimals)}";
    }
}
