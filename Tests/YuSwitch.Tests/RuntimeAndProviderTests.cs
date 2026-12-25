using System.Net;
using System.Text;
using Xunit;
using YuSwitch.Data.Entities;
using YuSwitch.Gateway;
using YuSwitch.Models;
using YuSwitch.Providers.OpenAI;

namespace YuSwitch.Tests;

public class RuntimeAndProviderTests
{
    [Fact]
    public void ConcurrencyLease_ReleasesTheSemaphoreItAcquiredAfterHotChange()
    {
        var state = new ServiceRuntimeState(1);
        Assert.True(state.TryEnter(new LimitConfig { Concurrency = 1 }, out var first));
        Assert.True(state.TryEnter(new LimitConfig { Concurrency = 2 }, out var second));
        var ex = Record.Exception(() => first!.Dispose());
        Assert.Null(ex);
        second!.Dispose();
    }

    [Fact]
    public async Task OpenAiStream_ExtractsToolCallsAndFinishReasonOnRawFastPath()
    {
        const string sse = "data: {\"id\":\"x\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"web_search\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" + "data: [DONE]\n\n";
        var handler = new StubHandler(sse);
        using var http = new HttpClient(handler);
        var service = new ServiceEntity { ServerUrl = "https://example.test/v1", CredentialsJson = "{\"api_key\":\"k\"}" };
        var provider = new OpenAIProvider(http, service);
        var request = new ChatRequest { Model = "gpt-test", ClientModel = "gpt-test", OriginalPayload = Encoding.UTF8.GetBytes("{}") };
        var chunks = new List<StreamChunk>();
        await foreach (var chunk in provider.StreamAsync(request)) chunks.Add(chunk);
        Assert.Single(chunks);
        Assert.Equal("tool_calls", chunks[0].Choices![0].FinishReason);
        Assert.Equal("web_search", chunks[0].Choices[0].Delta.ToolCalls![0].Function.Name);
    }

    [Fact]
    public async Task ClaudeListModels_UsesGetV1Models()
    {
        var handler = new StubHandler("{\"data\":[{\"id\":\"claude-test\"}],\"has_more\":false}", HttpMethod.Get);
        using var http = new HttpClient(handler);
        var service = new ServiceEntity { ServerUrl = "https://example.test", ProviderType = "claude", CredentialsJson = "{\"api_key\":\"k\"}" };
        var provider = new YuSwitch.Providers.Claude.ClaudeProvider(http, service);
        var models = await provider.ListModelsAsync();
        Assert.Single(models);
        Assert.Equal("claude-test", models[0].Id);
    }

    private sealed class StubHandler(string body, HttpMethod? expectedMethod = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(expectedMethod ?? HttpMethod.Post, request.Method);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream")
            });
        }
    }
}
