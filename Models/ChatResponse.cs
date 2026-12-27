using System.Text.Json;
using System.Text.Json.Serialization;

namespace YuSwitch.Models;

/// <summary>Unified non-streaming chat completion response.</summary>
public class ChatResponse
{
    public string Id { get; set; } = "";
    public string Object { get; set; } = "chat.completion";
    public long Created { get; set; }
    public string Model { get; set; } = "";
    public string? SystemFingerprint { get; set; }
    public List<Choice> Choices { get; set; } = new();
    public Usage? Usage { get; set; }

    /// <summary>Raw upstream response bytes, set only when they can be forwarded
    /// verbatim (no model-alias rewrite). Lets the endpoint return the upstream
    /// JSON untouched instead of re-serializing <see cref="ChatResponse"/>.</summary>
    [JsonIgnore]
    internal byte[]? RawPayload { get; set; }
}

public class Choice
{
    public int Index { get; set; }
    public ResponseMessage Message { get; set; } = new();
    public string FinishReason { get; set; } = ""; // stop, length, tool_calls, content_filter
}

public class ResponseMessage
{
    public string Role { get; set; } = "assistant";
    public string? Content { get; set; }
    public string? ReasoningContent { get; set; }
    public List<ToolCall>? ToolCalls { get; set; }
    /// <summary>Signature of the upstream Anthropic thinking block (in-process
    /// only — lets the Anthropic endpoint re-emit a verifiable thinking block).
    /// Never serialized to OpenAI clients.</summary>
    [JsonIgnore]
    public string? ThinkingSignature { get; set; }
    /// <summary>Opaque payload of a redacted_thinking block, same in-process role.</summary>
    [JsonIgnore]
    public string? RedactedThinkingData { get; set; }
}

/// <summary>One incremental streaming chunk (OpenAI chat.completion.chunk).</summary>
public class StreamChunk
{
    public string Id { get; set; } = "";
    public string Object { get; set; } = "chat.completion.chunk";
    public long Created { get; set; }
    public string Model { get; set; } = "";
    public List<StreamChoice>? Choices { get; set; }
    public Usage? Usage { get; set; }

    /// <summary>Raw bytes of the upstream `data:` JSON payload, set only when the
    /// chunk can be forwarded verbatim (no model-alias rewrite). Lets SseWriter
    /// write the original bytes back instead of re-serializing the chunk.</summary>
    [JsonIgnore]
    internal ReadOnlyMemory<byte>? RawPayload { get; set; }
}

public class StreamChoice
{
    public int Index { get; set; }
    public Delta Delta { get; set; } = new();
    public string? FinishReason { get; set; }
}

public class Delta
{
    public string? Role { get; set; }
    public string? Content { get; set; }
    public string? ReasoningContent { get; set; }
    public List<ToolCall>? ToolCalls { get; set; }
    /// <summary>signature_delta from a Claude upstream thinking block (in-process
    /// only — the Anthropic endpoint forwards it as a signature_delta event so the
    /// client can echo a verifiable thinking block in later history).</summary>
    [JsonIgnore]
    public string? ThinkingSignature { get; set; }
}

public class Usage : IJsonOnDeserialized
{
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int TotalTokens { get; set; }
    public int ReasoningTokens { get; set; }
    public int CacheCreationInputTokens { get; set; }
    public int CacheReadInputTokens { get; set; }

    /// <summary>True when PromptTokens already includes CacheReadInputTokens (e.g. OpenAI / DeepSeek),
    /// so billing avoids charging cached tokens at both input and cache-read rates.</summary>
    [JsonIgnore]
    public bool PromptTokensIncludeCached { get; set; }

    /// <summary>True when CompletionTokens already includes ReasoningTokens (e.g. OpenAI / DeepSeek),
    /// so billing can price reasoning tokens separately without double-charging.</summary>
    [JsonIgnore]
    public bool CompletionTokensIncludeReasoning { get; set; }

    /// <summary>Non-token billing units for image generation (images), TTS (characters), and STT (seconds).</summary>
    [JsonIgnore]
    public int ImageCount { get; set; }
    [JsonIgnore]
    public int CharCount { get; set; }
    [JsonIgnore]
    public decimal AudioSeconds { get; set; }

    // Overflow for unmapped usage keys: OpenAI nests these under
    // prompt_tokens_details / completion_tokens_details, and DeepSeek sends
    // top-level prompt_cache_hit_tokens. The snake_case naming policy does NOT
    // transform JsonExtensionData keys, so the raw snake_case names are stored
    // verbatim and flattened into the flat fields below. Future vendor fields
    // are also captured here (harmless pass-through on serialization).
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? Extra { get; set; }

    public void OnDeserialized()
    {
        if (Extra is null) return;

        // OpenAI: prompt_tokens_details.cached_tokens → cache read (included in prompt_tokens).
        if (Extra.TryGetValue("prompt_tokens_details", out var ptd)
            && ptd.TryGetProperty("cached_tokens", out var cached))
        {
            CacheReadInputTokens = Math.Max(CacheReadInputTokens, cached.GetInt32());
            PromptTokensIncludeCached = true;
        }

        // OpenAI / DeepSeek: completion_tokens_details.reasoning_tokens → reasoning (included in completion_tokens).
        if (Extra.TryGetValue("completion_tokens_details", out var ctd)
            && ctd.TryGetProperty("reasoning_tokens", out var rt))
        {
            ReasoningTokens = Math.Max(ReasoningTokens, rt.GetInt32());
            CompletionTokensIncludeReasoning = true;
        }

        // DeepSeek: top-level prompt_cache_hit_tokens → cache read (included in prompt_tokens).
        if (Extra.TryGetValue("prompt_cache_hit_tokens", out var pch))
        {
            CacheReadInputTokens = Math.Max(CacheReadInputTokens, pch.GetInt32());
            PromptTokensIncludeCached = true;
        }

        // cache_creation_input_tokens is Anthropic-only; OpenAI/DeepSeek never
        // send it, so it stays 0 for them — expected.
    }
}

/// <summary>OpenAI-standard error envelope.</summary>
public class ErrorResponse
{
    public ErrorDetail Error { get; set; } = new();
}

public class ErrorDetail
{
    public string Message { get; set; } = "";
    public string Type { get; set; } = "";
    // OpenAI spec: code and param are null when not applicable (not "").
    public string? Code { get; set; }
    public string? Param { get; set; }
}
