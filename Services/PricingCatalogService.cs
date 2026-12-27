using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using YuSwitch.Data;
using YuSwitch.Data.Entities;

namespace YuSwitch.Services;

/// <summary>
/// Global model pricing catalog + LiteLLM JSON importer + 3-layer price resolver
/// (Service Model override -> ModelCatalog DB -> Built-in fallback table).
/// </summary>
public sealed class PricingCatalogService
{
    public sealed record ResolvedModelPrice(
        string Source, // service | catalog | fallback
        string Currency,
        decimal InputPricePer1M,
        decimal OutputPricePer1M,
        decimal CacheReadPricePer1M,
        decimal CacheCreationPricePer1M,
        decimal ReasoningPricePer1M,
        int LongContextThreshold,
        decimal LongContextInputMultiplier,
        decimal LongContextOutputMultiplier,
        decimal PricePerImage = 0m,
        decimal PricePer1MChars = 0m,
        decimal PricePerAudioMinute = 0m);

    private static readonly List<ModelPriceEntity> BuiltInDefaults = new()
    {
        new() { ModelName = "gpt-4o", Currency = "USD", InputPricePer1M = 2.50m, OutputPricePer1M = 10.00m, CacheReadPricePer1M = 1.25m },
        new() { ModelName = "gpt-4o-mini", Currency = "USD", InputPricePer1M = 0.15m, OutputPricePer1M = 0.60m, CacheReadPricePer1M = 0.075m },
        new() { ModelName = "gpt-5.4", Currency = "USD", InputPricePer1M = 2.50m, OutputPricePer1M = 15.00m, CacheReadPricePer1M = 0.25m, CacheCreationPricePer1M = 2.50m, LongContextThreshold = 272000, LongContextInputMultiplier = 2.0m, LongContextOutputMultiplier = 1.5m },
        new() { ModelName = "gpt-5.4-mini", Currency = "USD", InputPricePer1M = 0.75m, OutputPricePer1M = 4.50m, CacheReadPricePer1M = 0.075m },
        new() { ModelName = "o3", Currency = "USD", InputPricePer1M = 2.00m, OutputPricePer1M = 8.00m, CacheReadPricePer1M = 0.50m, ReasoningPricePer1M = 8.00m },
        new() { ModelName = "claude-opus-4.5", Currency = "USD", InputPricePer1M = 5.00m, OutputPricePer1M = 25.00m, CacheReadPricePer1M = 0.50m, CacheCreationPricePer1M = 6.25m },
        new() { ModelName = "claude-opus-4.6", Currency = "USD", InputPricePer1M = 5.00m, OutputPricePer1M = 25.00m, CacheReadPricePer1M = 0.50m, CacheCreationPricePer1M = 6.25m },
        new() { ModelName = "claude-sonnet-4", Currency = "USD", InputPricePer1M = 3.00m, OutputPricePer1M = 15.00m, CacheReadPricePer1M = 0.30m, CacheCreationPricePer1M = 3.75m, LongContextThreshold = 200000, LongContextInputMultiplier = 2.0m, LongContextOutputMultiplier = 1.5m },
        new() { ModelName = "claude-3-5-sonnet", Currency = "USD", InputPricePer1M = 3.00m, OutputPricePer1M = 15.00m, CacheReadPricePer1M = 0.30m, CacheCreationPricePer1M = 3.75m },
        new() { ModelName = "claude-3-5-haiku", Currency = "USD", InputPricePer1M = 0.80m, OutputPricePer1M = 4.00m, CacheReadPricePer1M = 0.08m, CacheCreationPricePer1M = 1.00m },
        new() { ModelName = "gemini-2.5-pro", Currency = "USD", InputPricePer1M = 1.25m, OutputPricePer1M = 10.00m, CacheReadPricePer1M = 0.3125m, LongContextThreshold = 200000, LongContextInputMultiplier = 2.0m, LongContextOutputMultiplier = 1.5m },
        new() { ModelName = "gemini-2.5-flash", Currency = "USD", InputPricePer1M = 0.30m, OutputPricePer1M = 2.50m, CacheReadPricePer1M = 0.075m },
        new() { ModelName = "deepseek-chat", Currency = "CNY", InputPricePer1M = 2.00m, OutputPricePer1M = 8.00m, CacheReadPricePer1M = 0.20m },
        new() { ModelName = "deepseek-reasoner", Currency = "CNY", InputPricePer1M = 4.00m, OutputPricePer1M = 16.00m, CacheReadPricePer1M = 1.00m, ReasoningPricePer1M = 16.00m },
        new() { ModelName = "glm-4-plus", Currency = "CNY", InputPricePer1M = 50.00m, OutputPricePer1M = 50.00m },
        new() { ModelName = "glm-4-flash", Currency = "CNY", InputPricePer1M = 0.10m, OutputPricePer1M = 0.10m },
        new() { ModelName = "text-embedding-3-small", Currency = "USD", InputPricePer1M = 0.02m },
        new() { ModelName = "text-embedding-3-large", Currency = "USD", InputPricePer1M = 0.13m },
        new() { ModelName = "bge-m3", Currency = "CNY", InputPricePer1M = 0.07m },
        new() { ModelName = "bge-reranker-v2-m3", Currency = "CNY", InputPricePer1M = 0.07m },
        new() { ModelName = "jina-reranker-v2-base-multilingual", Currency = "USD", InputPricePer1M = 0.02m },
        new() { ModelName = "gpt-image-1", Currency = "USD", InputPricePer1M = 5.00m, OutputPricePer1M = 40.00m, PricePerImage = 0.04m },
        new() { ModelName = "dall-e-3", Currency = "USD", PricePerImage = 0.04m },
        new() { ModelName = "tts-1", Currency = "USD", PricePer1MChars = 15.00m },
        new() { ModelName = "tts-1-hd", Currency = "USD", PricePer1MChars = 30.00m },
        new() { ModelName = "whisper-1", Currency = "USD", PricePerAudioMinute = 0.006m },
    };

    public static async Task SeedDefaultsIfEmptyAsync(AppDbContext db, CancellationToken ct = default)
    {
        var alreadySeeded = await db.Settings.AsNoTracking()
            .AnyAsync(s => s.Key == "catalog_seeded_v1", ct);
        if (alreadySeeded) return;

        if (!await db.ModelCatalog.AnyAsync(ct))
        {
            var now = DateTime.UtcNow;
            foreach (var d in BuiltInDefaults)
            {
                db.ModelCatalog.Add(new ModelPriceEntity
                {
                    ModelName = d.ModelName,
                    Currency = d.Currency,
                    InputPricePer1M = d.InputPricePer1M,
                    OutputPricePer1M = d.OutputPricePer1M,
                    CacheReadPricePer1M = d.CacheReadPricePer1M,
                    CacheCreationPricePer1M = d.CacheCreationPricePer1M,
                    ReasoningPricePer1M = d.ReasoningPricePer1M,
                    LongContextThreshold = d.LongContextThreshold,
                    LongContextInputMultiplier = d.LongContextInputMultiplier > 0 ? d.LongContextInputMultiplier : 1.0m,
                    LongContextOutputMultiplier = d.LongContextOutputMultiplier > 0 ? d.LongContextOutputMultiplier : 1.0m,
                    PricePerImage = d.PricePerImage,
                    PricePer1MChars = d.PricePer1MChars,
                    PricePerAudioMinute = d.PricePerAudioMinute,
                    UpdatedAt = now,
                });
            }
        }
        db.Settings.Add(new SettingEntity { Key = "catalog_seeded_v1", Value = "1" });
        await db.SaveChangesAsync(ct);
    }

    public static ResolvedModelPrice? Resolve(
        string requestedModel,
        ModelEntity? serviceModel,
        IReadOnlyList<ModelPriceEntity> catalog)
    {
        // Layer 1: Explicit per-service model override (any non-zero price field)
        if (serviceModel is not null &&
            (serviceModel.InputPricePer1M > 0 ||
             serviceModel.OutputPricePer1M > 0 ||
             serviceModel.CacheReadPricePer1M > 0 ||
             serviceModel.CacheCreationPricePer1M > 0 ||
             serviceModel.ReasoningPricePer1M > 0 ||
             serviceModel.PricePerImage > 0 ||
             serviceModel.PricePer1MChars > 0 ||
             serviceModel.PricePerAudioMinute > 0))
        {
            return new ResolvedModelPrice(
                Source: "service",
                Currency: string.IsNullOrWhiteSpace(serviceModel.Currency) ? "USD" : serviceModel.Currency.Trim().ToUpperInvariant(),
                InputPricePer1M: serviceModel.InputPricePer1M,
                OutputPricePer1M: serviceModel.OutputPricePer1M,
                CacheReadPricePer1M: serviceModel.CacheReadPricePer1M,
                CacheCreationPricePer1M: serviceModel.CacheCreationPricePer1M,
                ReasoningPricePer1M: serviceModel.ReasoningPricePer1M,
                LongContextThreshold: serviceModel.LongContextThreshold,
                LongContextInputMultiplier: serviceModel.LongContextInputMultiplier > 0 ? serviceModel.LongContextInputMultiplier : 1.0m,
                LongContextOutputMultiplier: serviceModel.LongContextOutputMultiplier > 0 ? serviceModel.LongContextOutputMultiplier : 1.0m,
                PricePerImage: serviceModel.PricePerImage,
                PricePer1MChars: serviceModel.PricePer1MChars,
                PricePerAudioMinute: serviceModel.PricePerAudioMinute);
        }

        // Layer 2: Global ModelCatalog table (exact, upstream model, or longest prefix match)
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(requestedModel)) candidates.Add(requestedModel.Trim());
        if (serviceModel is not null)
        {
            if (!string.IsNullOrWhiteSpace(serviceModel.ModelName)) candidates.Add(serviceModel.ModelName.Trim());
            if (!string.IsNullOrWhiteSpace(serviceModel.UpstreamModel)) candidates.Add(serviceModel.UpstreamModel.Trim());
        }

        var catMatch = MatchCatalog(candidates, catalog);
        if (catMatch is not null)
        {
            return new ResolvedModelPrice(
                Source: "catalog",
                Currency: string.IsNullOrWhiteSpace(catMatch.Currency) ? "USD" : catMatch.Currency.Trim().ToUpperInvariant(),
                InputPricePer1M: catMatch.InputPricePer1M,
                OutputPricePer1M: catMatch.OutputPricePer1M,
                CacheReadPricePer1M: catMatch.CacheReadPricePer1M,
                CacheCreationPricePer1M: catMatch.CacheCreationPricePer1M,
                ReasoningPricePer1M: catMatch.ReasoningPricePer1M,
                LongContextThreshold: serviceModel?.LongContextThreshold > 0 ? serviceModel.LongContextThreshold : catMatch.LongContextThreshold,
                LongContextInputMultiplier: serviceModel?.LongContextInputMultiplier > 1m ? serviceModel.LongContextInputMultiplier : (catMatch.LongContextInputMultiplier > 0 ? catMatch.LongContextInputMultiplier : 1.0m),
                LongContextOutputMultiplier: serviceModel?.LongContextOutputMultiplier > 1m ? serviceModel.LongContextOutputMultiplier : (catMatch.LongContextOutputMultiplier > 0 ? catMatch.LongContextOutputMultiplier : 1.0m),
                PricePerImage: serviceModel?.PricePerImage > 0 ? serviceModel.PricePerImage : catMatch.PricePerImage,
                PricePer1MChars: serviceModel?.PricePer1MChars > 0 ? serviceModel.PricePer1MChars : catMatch.PricePer1MChars,
                PricePerAudioMinute: serviceModel?.PricePerAudioMinute > 0 ? serviceModel.PricePerAudioMinute : catMatch.PricePerAudioMinute);
        }

        // Layer 3: Built-in fallback table
        var fbMatch = MatchCatalog(candidates, BuiltInDefaults);
        if (fbMatch is not null)
        {
            return new ResolvedModelPrice(
                Source: "fallback",
                Currency: fbMatch.Currency,
                InputPricePer1M: fbMatch.InputPricePer1M,
                OutputPricePer1M: fbMatch.OutputPricePer1M,
                CacheReadPricePer1M: fbMatch.CacheReadPricePer1M,
                CacheCreationPricePer1M: fbMatch.CacheCreationPricePer1M,
                ReasoningPricePer1M: fbMatch.ReasoningPricePer1M,
                LongContextThreshold: fbMatch.LongContextThreshold,
                LongContextInputMultiplier: fbMatch.LongContextInputMultiplier,
                LongContextOutputMultiplier: fbMatch.LongContextOutputMultiplier,
                PricePerImage: fbMatch.PricePerImage,
                PricePer1MChars: fbMatch.PricePer1MChars,
                PricePerAudioMinute: fbMatch.PricePerAudioMinute);
        }

        // Layer 4: If a ModelEntity row exists with explicit 0 prices (no catalog match), return 0 price
        if (serviceModel is not null)
        {
            return new ResolvedModelPrice(
                Source: "service",
                Currency: string.IsNullOrWhiteSpace(serviceModel.Currency) ? "USD" : serviceModel.Currency.Trim().ToUpperInvariant(),
                InputPricePer1M: 0m,
                OutputPricePer1M: 0m,
                CacheReadPricePer1M: 0m,
                CacheCreationPricePer1M: 0m,
                ReasoningPricePer1M: 0m,
                LongContextThreshold: serviceModel.LongContextThreshold,
                LongContextInputMultiplier: serviceModel.LongContextInputMultiplier > 0 ? serviceModel.LongContextInputMultiplier : 1.0m,
                LongContextOutputMultiplier: serviceModel.LongContextOutputMultiplier > 0 ? serviceModel.LongContextOutputMultiplier : 1.0m);
        }

        return null;
    }

    public static ResolvedModelPrice? ResolveUpstream(ModelEntity? serviceModel, ResolvedModelPrice downstreamPrice)
    {
        if (serviceModel is null || !serviceModel.HasExplicitUpstreamPrice())
            return null;

        var currency = !string.IsNullOrWhiteSpace(serviceModel.UpstreamCurrency)
            ? serviceModel.UpstreamCurrency.Trim().ToUpperInvariant()
            : (!string.IsNullOrWhiteSpace(serviceModel.Currency)
                ? serviceModel.Currency.Trim().ToUpperInvariant()
                : downstreamPrice.Currency);

        return new ResolvedModelPrice(
            Source: "service-upstream",
            Currency: currency,
            InputPricePer1M: serviceModel.UpstreamInputPricePer1M,
            OutputPricePer1M: serviceModel.UpstreamOutputPricePer1M,
            CacheReadPricePer1M: serviceModel.UpstreamCacheReadPricePer1M,
            CacheCreationPricePer1M: serviceModel.UpstreamCacheCreationPricePer1M,
            ReasoningPricePer1M: serviceModel.UpstreamReasoningPricePer1M,
            LongContextThreshold: serviceModel.LongContextThreshold > 0 ? serviceModel.LongContextThreshold : downstreamPrice.LongContextThreshold,
            LongContextInputMultiplier: serviceModel.LongContextInputMultiplier > 1m ? serviceModel.LongContextInputMultiplier : downstreamPrice.LongContextInputMultiplier,
            LongContextOutputMultiplier: serviceModel.LongContextOutputMultiplier > 1m ? serviceModel.LongContextOutputMultiplier : downstreamPrice.LongContextOutputMultiplier);
    }

    private static ModelPriceEntity? MatchCatalog(List<string> candidates, IReadOnlyList<ModelPriceEntity> catalog)
    {
        if (catalog.Count == 0 || candidates.Count == 0) return null;

        // 1. Exact case-insensitive match
        foreach (var cand in candidates)
        {
            var exact = catalog.FirstOrDefault(c => c.ModelName.Equals(cand, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
        }

        // 2. Normalized prefix match (e.g. "claude-sonnet-4-20250514" -> "claude-sonnet-4",
        //    and "openai/gpt-test-1" imported from LiteLLM matches "gpt-test-1")
        ModelPriceEntity? best = null;
        int bestLen = 0;
        foreach (var cand in candidates)
        {
            var norm = cand.Contains('/') ? cand[(cand.LastIndexOf('/') + 1)..] : cand;
            foreach (var entry in catalog)
            {
                var entryNorm = entry.ModelName.Contains('/')
                    ? entry.ModelName[(entry.ModelName.LastIndexOf('/') + 1)..]
                    : entry.ModelName;
                if (norm.StartsWith(entryNorm, StringComparison.OrdinalIgnoreCase) && entryNorm.Length > bestLen)
                {
                    best = entry;
                    bestLen = entryNorm.Length;
                }
            }
        }
        return best;
    }

    public static async Task<(int Added, int Updated, int Skipped)> ImportLiteLlmJsonAsync(
        IDbContextFactory<AppDbContext> dbf,
        string json,
        bool overwriteExisting,
        CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("JSON root must be an object keyed by model name");

        await using var db = await dbf.CreateDbContextAsync(ct);
        var existing = await db.ModelCatalog.ToDictionaryAsync(x => x.ModelName, StringComparer.OrdinalIgnoreCase, ct);
        int added = 0, updated = 0, skipped = 0;
        var now = DateTime.UtcNow;

        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (prop.Name == "sample_spec" || prop.Value.ValueKind != JsonValueKind.Object)
            {
                skipped++;
                continue;
            }
            var el = prop.Value;
            var inTok = ReadDec(el, "input_cost_per_token");
            var outTok = ReadDec(el, "output_cost_per_token");
            var crTok = ReadDec(el, "cache_read_input_token_cost");
            var ccTok = ReadDec(el, "cache_creation_input_token_cost");
            var imgUnit = Math.Max(ReadDec(el, "input_cost_per_image"), ReadDec(el, "output_cost_per_image"));
            var charUnit = ReadDec(el, "input_cost_per_character");
            var audSec = Math.Max(ReadDec(el, "input_cost_per_audio_per_second"), ReadDec(el, "input_cost_per_second"));
            if (inTok <= 0 && outTok <= 0 && imgUnit <= 0 && charUnit <= 0 && audSec <= 0)
            {
                skipped++;
                continue;
            }

            var in1M = decimal.Round(inTok * 1_000_000m, 6, MidpointRounding.AwayFromZero);
            var out1M = decimal.Round(outTok * 1_000_000m, 6, MidpointRounding.AwayFromZero);
            var cr1M = decimal.Round(crTok * 1_000_000m, 6, MidpointRounding.AwayFromZero);
            var cc1M = decimal.Round(ccTok * 1_000_000m, 6, MidpointRounding.AwayFromZero);
            var perImg = decimal.Round(imgUnit, 6, MidpointRounding.AwayFromZero);
            var per1MChars = decimal.Round(charUnit * 1_000_000m, 6, MidpointRounding.AwayFromZero);
            var perAudMin = decimal.Round(audSec * 60m, 6, MidpointRounding.AwayFromZero);

            int lcThreshold = 0;
            decimal lcInMult = 1.0m, lcOutMult = 1.0m;
            var inAbove200k = ReadDec(el, "input_cost_per_token_above_200k_tokens");
            var outAbove200k = ReadDec(el, "output_cost_per_token_above_200k_tokens");
            if (inAbove200k > 0 && inTok > 0)
            {
                lcThreshold = 200_000;
                lcInMult = decimal.Round(inAbove200k / inTok, 4, MidpointRounding.AwayFromZero);
                if (outAbove200k > 0 && outTok > 0)
                    lcOutMult = decimal.Round(outAbove200k / outTok, 4, MidpointRounding.AwayFromZero);
            }

            if (existing.TryGetValue(prop.Name, out var row))
            {
                if (!overwriteExisting) { skipped++; continue; }
                row.Currency = "USD";
                row.InputPricePer1M = in1M;
                row.OutputPricePer1M = out1M;
                row.CacheReadPricePer1M = cr1M;
                row.CacheCreationPricePer1M = cc1M;
                row.PricePerImage = perImg;
                row.PricePer1MChars = per1MChars;
                row.PricePerAudioMinute = perAudMin;
                row.LongContextThreshold = lcThreshold;
                row.LongContextInputMultiplier = lcInMult;
                row.LongContextOutputMultiplier = lcOutMult;
                row.UpdatedAt = now;
                updated++;
            }
            else
            {
                var entity = new ModelPriceEntity
                {
                    ModelName = prop.Name.Length > 128 ? prop.Name[..128] : prop.Name,
                    Currency = "USD",
                    InputPricePer1M = in1M,
                    OutputPricePer1M = out1M,
                    CacheReadPricePer1M = cr1M,
                    CacheCreationPricePer1M = cc1M,
                    PricePerImage = perImg,
                    PricePer1MChars = per1MChars,
                    PricePerAudioMinute = perAudMin,
                    LongContextThreshold = lcThreshold,
                    LongContextInputMultiplier = lcInMult,
                    LongContextOutputMultiplier = lcOutMult,
                    UpdatedAt = now,
                };
                db.ModelCatalog.Add(entity);
                existing[prop.Name] = entity;
                added++;
            }
        }

        await db.SaveChangesAsync(ct);
        return (added, updated, skipped);
    }

    private static decimal ReadDec(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) && d > 0 ? d : 0m;
}
