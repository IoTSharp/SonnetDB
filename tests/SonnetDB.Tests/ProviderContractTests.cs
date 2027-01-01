using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.Configuration;
using SonnetDB.Contracts;
using SonnetDB.Copilot;
using Xunit;

namespace SonnetDB.Tests;

public sealed class ProviderContractTests
{
    [Fact]
    public async Task ChatCompletion_ParsesUsageFinishReasonAndToolCall()
    {
        var handler = new StubHandler((request, _) =>
        {
            Assert.Equal("/v1/chat/completions", request.RequestUri?.AbsolutePath);
            return Task.FromResult(JsonResponse("""
                {
                  "model":"chat-model",
                  "choices":[
                    {
                      "index":0,
                      "message":{
                        "role":"assistant",
                        "content":null,
                        "tool_calls":[
                          {"id":"call-1","type":"function","index":0,"function":{"name":"lookup","arguments":"x"}}
                        ]
                      },
                      "finish_reason":"tool_calls"
                    }
                  ],
                  "usage":{"prompt_tokens":2,"completion_tokens":3,"total_tokens":5}
                }
                """));
        });
        var provider = new OpenAICompatibleChatProvider(
            new CopilotChatOptions
            {
                Endpoint = "https://copilot.example/v1/",
                ApiKey = "secret-key",
                Model = "chat-model",
            },
            new StubHttpClientFactory(handler));

        ChatCompletionResult result = await provider.CompleteDetailedAsync(
            new ChatCompletionRequest(
                [new AiMessage("user", "lookup")],
                Tools: [new ChatToolDefinition("lookup", "Look up a value", "{\"type\":\"object\"}")]));

        Assert.Null(result.Content);
        Assert.Equal("tool_calls", result.FinishReason);
        Assert.Equal("chat-model", result.Model);
        Assert.Equal(5, result.Usage?.TotalTokens);
        var call = Assert.Single(result.ToolCalls);
        Assert.Equal("call-1", call.Id);
        Assert.Equal("lookup", call.Name);
        Assert.Equal("x", call.ArgumentsJson);
    }

    [Fact]
    public async Task ChatStream_ParsesChunksAndDoneMarker()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "data: {\"model\":\"chat-model\",\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"hel\"},\"finish_reason\":null}]}\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"lo\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":2,\"total_tokens\":3}}\n" +
                "data: [DONE]\n",
                Encoding.UTF8,
                "text/event-stream"),
        }));
        var provider = new OpenAICompatibleChatProvider(
            new CopilotChatOptions
            {
                Endpoint = "https://copilot.example/v1/",
                ApiKey = "secret-key",
                Model = "chat-model",
            },
            new StubHttpClientFactory(handler));

        var events = new List<ChatStreamEvent>();
        await foreach (ChatStreamEvent item in provider.StreamAsync(
            new ChatCompletionRequest([new AiMessage("user", "hello")]),
            CancellationToken.None))
        {
            events.Add(item);
        }

        Assert.Equal(3, events.Count);
        Assert.Equal("hel", events[0].DeltaText);
        Assert.Equal("lo", events[1].DeltaText);
        Assert.Equal("stop", events[1].FinishReason);
        Assert.Equal(3, events[1].Usage?.TotalTokens);
        Assert.True(events[2].Done);
    }

    [Fact]
    public async Task EmbeddingBatch_UsesModelsSnapshotAndPreservesInputOrder()
    {
        int modelCalls = 0;
        int embeddingCalls = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("/models", StringComparison.Ordinal) == true)
            {
                modelCalls++;
                return Task.FromResult(JsonResponse("""
                    {"data":[{"id":"embedding-model","revision":"r1","capabilities":{"embeddings":true}}]}
                    """));
            }

            embeddingCalls++;
            return Task.FromResult(JsonResponse("""
                {"model":"embedding-model","data":[
                  {"index":1,"embedding":[4,5,6]},
                  {"index":0,"embedding":[1,2,3]}
                ]}
                """));
        });
        var provider = new OpenAICompatibleEmbeddingProvider(
            new CopilotEmbeddingOptions
            {
                Endpoint = "https://copilot.example/v1/",
                ApiKey = "secret-key",
                Dimensions = 3,
                Normalization = SonnetDB.SemanticContent.EmbeddingNormalization.None,
            },
            new StubHttpClientFactory(handler));

        IReadOnlyList<float[]> vectors = await provider.EmbedBatchAsync(["first", "second"]);
        ProviderCapabilityStatus status = await provider.GetCapabilityStatusAsync();

        Assert.Equal(1, modelCalls);
        Assert.Equal(1, embeddingCalls);
        Assert.Equal([1f, 2f, 3f], vectors[0]);
        Assert.Equal([4f, 5f, 6f], vectors[1]);
        Assert.True(status.Ready);
        Assert.Equal("embedding-model", Assert.Single(status.Capabilities!.Models).Id);
        Assert.Equal(ProviderCapabilityState.Supported, status.Capabilities.Models[0].Embeddings);
    }

    [Fact]
    public async Task ProviderFailures_ClassifyHttpProtocolCancellationAndTimeout()
    {
        var rateLimited = new OpenAICompatibleChatProvider(
            new CopilotChatOptions { Endpoint = "https://copilot.example/v1/", Model = "chat-model" },
            new StubHttpClientFactory(new StaticHandler(HttpStatusCode.TooManyRequests, "rate limit")));
        var rateError = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            rateLimited.CompleteDetailedAsync(new ChatCompletionRequest([new AiMessage("user", "x")])).AsTask());
        Assert.Equal(ProviderErrorCode.RateLimited, rateError.ErrorCode);
        Assert.True(rateError.CanRetry);

        var serverErrorProvider = new OpenAICompatibleChatProvider(
            new CopilotChatOptions { Endpoint = "https://copilot.example/v1/", Model = "chat-model" },
            new StubHttpClientFactory(new StaticHandler(HttpStatusCode.BadGateway, "upstream")));
        var serverError = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            serverErrorProvider.CompleteDetailedAsync(new ChatCompletionRequest([new AiMessage("user", "x")])).AsTask());
        Assert.Equal(ProviderErrorCode.ServerError, serverError.ErrorCode);
        Assert.True(serverError.CanRetry);

        var badJsonProvider = new OpenAICompatibleChatProvider(
            new CopilotChatOptions { Endpoint = "https://copilot.example/v1/", Model = "chat-model" },
            new StubHttpClientFactory(new StaticHandler(HttpStatusCode.OK, "{bad")));
        var badJson = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            badJsonProvider.CompleteDetailedAsync(new ChatCompletionRequest([new AiMessage("user", "x")])).AsTask());
        Assert.Equal(ProviderErrorCode.ProtocolError, badJson.ErrorCode);

        var cancelledProvider = new OpenAICompatibleChatProvider(
            new CopilotChatOptions { Endpoint = "https://copilot.example/v1/", Model = "chat-model" },
            new StubHttpClientFactory(new DelayedHandler(TimeSpan.FromSeconds(2))));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancelledError = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            cancelledProvider.CompleteDetailedAsync(
                new ChatCompletionRequest([new AiMessage("user", "x")]),
                cancelled.Token).AsTask());
        Assert.Equal(ProviderErrorCode.Cancelled, cancelledError.ErrorCode);
        Assert.Equal(ProviderSubmissionState.Cancelled, cancelledError.SubmissionState);

        var timeoutProvider = new OpenAICompatibleChatProvider(
            new CopilotChatOptions
            {
                Endpoint = "https://copilot.example/v1/",
                Model = "chat-model",
                TimeoutSeconds = 1,
            },
            new StubHttpClientFactory(new DelayedHandler(TimeSpan.FromSeconds(2))));
        var timeoutError = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            timeoutProvider.CompleteDetailedAsync(new ChatCompletionRequest([new AiMessage("user", "x")])).AsTask());
        Assert.Equal(ProviderErrorCode.TimedOut, timeoutError.ErrorCode);
        Assert.Equal(ProviderSubmissionState.TimedOut, timeoutError.SubmissionState);
    }

    private static HttpResponseMessage JsonResponse(string body)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => callback(request, cancellationToken);
    }

    private sealed class StaticHandler(HttpStatusCode statusCode, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class DelayedHandler(TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            return JsonResponse("{\"choices\":[{\"message\":{\"content\":\"late\"}}]}");
        }
    }
}
