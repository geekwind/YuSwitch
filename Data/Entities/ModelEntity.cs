using System.ComponentModel.DataAnnotations;

namespace YuSwitch.Data.Entities;

/// <summary>
/// A model served by a service. A model name (e.g. "gpt-4o") can map to
/// multiple services for load balancing / failover.
///
/// Model name mapping: <see cref="ModelName"/> is the name exposed to clients
/// (the unified alias). <see cref="UpstreamModel"/> is the actual model name
/// sent to this service's upstream. When UpstreamModel is empty, ModelName is
/// used as-is. This lets one logical model resolve to different real names
/// across providers — e.g. client requests "model-alias", service A serves it as
/// "model-name-A", service B serves it as "model-name-B".
/// </summary>
public class ModelEntity
{
    // Editing a detached model must retain pricing and capabilities outside this form.
    internal ModelEntity CopyForEdit() => (ModelEntity)MemberwiseClone();

    public int Id { get; set; }

    public int ServiceId { get; set; }
    public ServiceEntity Service { get; set; } = null!;

    /// <summary>Model name as exposed to clients (unified alias, e.g. "model-alias").</summary>
    [Required, MaxLength(128)]
    public string ModelName { get; set; } = "";

    /// <summary>Actual model name to send to this service's upstream.
    /// Empty = use ModelName as-is. This is the per-service name mapping.</summary>
    [MaxLength(128)]
    public string UpstreamModel { get; set; } = "";

    /// <summary>Comma-separated additional aliases that should also resolve to
    /// this row (e.g. "model-name-A,model-name-B"). Lets a service register
    /// its real model under several client-facing names without duplicate rows.</summary>
    [MaxLength(512)]
    public string Aliases { get; set; } = "";

    public bool Enabled { get; set; } = true;

    public bool SupportsVision { get; set; } = false;
    public bool SupportsTools { get; set; } = true;
    public bool SupportsReasoning { get; set; } = false;
    public bool SupportsEmbeddings { get; set; } = false;
    public bool SupportsRerank { get; set; } = false;
    public bool SupportsImageGen { get; set; } = false;
    public bool SupportsAudio { get; set; } = false;
    public decimal InputPricePer1M { get; set; }
    public decimal OutputPricePer1M { get; set; }
    public decimal CacheReadPricePer1M { get; set; }
    public decimal CacheCreationPricePer1M { get; set; }
    public decimal ReasoningPricePer1M { get; set; }
    /// <summary>Per-image price (in Currency) for image generation/edits when token billing is unavailable.</summary>
    public decimal PricePerImage { get; set; }
    /// <summary>Per-1M-characters price (in Currency) for TTS speech models.</summary>
    public decimal PricePer1MChars { get; set; }
    /// <summary>Per-audio-minute price (in Currency) for Whisper/transcription/translation models.</summary>
    public decimal PricePerAudioMinute { get; set; }
    public int LongContextThreshold { get; set; }
    public decimal LongContextInputMultiplier { get; set; } = 1.0m;
    public decimal LongContextOutputMultiplier { get; set; } = 1.0m;
    public string Currency { get; set; } = "USD";

    // Optional explicit upstream procurement pricing for this service+model.
    // When all Upstream*PricePer1M are 0, upstream cost falls back to BaseCost * Service.CostMultiplier.
    [MaxLength(16)]
    public string UpstreamCurrency { get; set; } = "";
    public decimal UpstreamInputPricePer1M { get; set; }
    public decimal UpstreamOutputPricePer1M { get; set; }
    public decimal UpstreamCacheReadPricePer1M { get; set; }
    public decimal UpstreamCacheCreationPricePer1M { get; set; }
    public decimal UpstreamReasoningPricePer1M { get; set; }

    public bool HasExplicitUpstreamPrice() =>
        UpstreamInputPricePer1M > 0 ||
        UpstreamOutputPricePer1M > 0 ||
        UpstreamCacheReadPricePer1M > 0 ||
        UpstreamCacheCreationPricePer1M > 0 ||
        UpstreamReasoningPricePer1M > 0;

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>True if this row serves the requested model name (exact or alias match).</summary>
    public bool Matches(string requestedModel) =>
        string.Equals(ModelName, requestedModel, StringComparison.OrdinalIgnoreCase) ||
        (Aliases?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                 .Contains(requestedModel, StringComparer.OrdinalIgnoreCase) ?? false);

    /// <summary>The model name to send upstream: UpstreamModel if set, else ModelName.</summary>
    public string ResolveUpstreamModel() =>
        string.IsNullOrWhiteSpace(UpstreamModel) ? ModelName : UpstreamModel;
}
