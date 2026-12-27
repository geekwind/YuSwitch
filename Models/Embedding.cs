using System.Text.Json.Serialization;

namespace YuSwitch.Models;

public class EmbeddingRequest
{
    public string Model { get; set; } = "";
    public List<string> Input { get; set; } = new();
    public string? User { get; set; }

    [JsonIgnore]
    public byte[]? OriginalPayload { get; set; }
    [JsonIgnore]
    public string ClientModel { get; set; } = "";
    [JsonIgnore]
    public int TokenInputCount { get; set; }
    [JsonIgnore]
    public string TraceRequestId { get; set; } = "";
    [JsonIgnore]
    public string BillingId { get; set; } = "";
    [JsonIgnore]
    public string BillingRequestHash { get; set; } = "";
    [JsonIgnore]
    public int? BillingUserId { get; set; }
    [JsonIgnore]
    public int? BillingApiKeyId { get; set; }
    [JsonIgnore]
    public int? BillingGroupId { get; set; }
    [JsonIgnore]
    internal YuSwitch.Data.Entities.UsageLogEntity? LastUsageLog { get; set; }
}

public class EmbeddingResponse
{
    public string Object { get; set; } = "list";
    public List<EmbeddingData> Data { get; set; } = new();
    public string Model { get; set; } = "";
    public Usage? Usage { get; set; }
    [JsonIgnore]
    public byte[]? RawPayload { get; set; }
}

public class EmbeddingData
{
    public string Object { get; set; } = "embedding";
    public int Index { get; set; }
    public float[] Embedding { get; set; } = Array.Empty<float>();
}
