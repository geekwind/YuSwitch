using System.Net.Http.Headers;
using YuSwitch.Data.Entities;

namespace YuSwitch.Models;

public sealed record MultipartFilePart(string FieldName, string FileName, string ContentType, byte[] Data);

/// <summary>
/// Buffered multipart/form-data payload allowing GatewayService to retry/failover
/// across multiple upstream services while rewriting the "model" field per attempt.
/// </summary>
public sealed class MultipartRelayPayload
{
    public Dictionary<string, List<string>> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<MultipartFilePart> Files { get; } = new();

    public static async Task<MultipartRelayPayload> ReadFromRequestAsync(HttpRequest request, CancellationToken ct)
    {
        var form = await request.ReadFormAsync(ct);
        var relay = new MultipartRelayPayload();
        foreach (var kv in form)
        {
            var list = new List<string>(kv.Value.Count);
            foreach (var v in kv.Value)
                if (v is not null) list.Add(v);
            relay.Fields[kv.Key] = list;
        }
        foreach (var file in form.Files)
        {
            await using var ms = new MemoryStream();
            await file.CopyToAsync(ms, ct);
            relay.Files.Add(new MultipartFilePart(
                file.Name,
                string.IsNullOrWhiteSpace(file.FileName) ? "upload.bin" : file.FileName,
                string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
                ms.ToArray()));
        }
        return relay;
    }

    public string GetFirstField(string name) =>
        Fields.TryGetValue(name, out var list) && list.Count > 0 ? list[0] : "";

    public MultipartFormDataContent BuildHttpContent(string upstreamModel)
    {
        var content = new MultipartFormDataContent();
        foreach (var kv in Fields)
        {
            if (string.Equals(kv.Key, "model", StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var v in kv.Value)
                content.Add(new StringContent(v), kv.Key);
        }
        content.Add(new StringContent(upstreamModel), "model");

        foreach (var f in Files)
        {
            var fc = new ByteArrayContent(f.Data);
            if (MediaTypeHeaderValue.TryParse(f.ContentType, out var mt))
                fc.Headers.ContentType = mt;
            content.Add(fc, f.FieldName, f.FileName);
        }
        return content;
    }
}

public sealed class GatewayMediaContext
{
    public string ClientModel { get; set; } = "";
    public string TraceRequestId { get; set; } = "";
    public string BillingId { get; set; } = "";
    public string BillingRequestHash { get; set; } = "";
    public int? BillingUserId { get; set; }
    public int? BillingApiKeyId { get; set; }
    public int? BillingGroupId { get; set; }
    public Dictionary<string, string>? ExtraHeaders { get; set; }
    public string PromptPreview { get; set; } = "";
    internal UsageLogEntity? LastUsageLog { get; set; }
}

public sealed record RerankGatewayResult(byte[] Body, int PromptTokens, int TotalTokens);

public sealed record ImageGatewayResult(byte[] Body, Usage? Usage, int ImageCount);

public sealed record AudioSpeechResult(byte[] Bytes, string ContentType, Usage? Usage);

public sealed record AudioTranscribeResult(byte[] Body, string ContentType, decimal? DurationSeconds, Usage? Usage);
