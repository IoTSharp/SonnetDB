using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SonnetDB.Configuration;
using SonnetDB.Contracts;
using SonnetDB.Json;
using SonnetDB.SemanticContent;

namespace SonnetDB.Copilot;

/// <summary>
/// 基于 OpenAI-compatible 协议的 chat provider。
/// </summary>
public sealed class OpenAICompatibleChatProvider : IChatProvider, IProviderCapabilitySource
{
    private readonly CopilotChatOptions _options;
    private readonly OpenAICompatibleProviderClient _client;
    private readonly SemaphoreSlim _capabilityGate = new(1, 1);
    private ProviderCapabilitySnapshot? _capabilitySnapshot;

    /// <summary>创建 OpenAI-compatible chat provider。</summary>
    public OpenAICompatibleChatProvider(
        CopilotChatOptions options,
        IHttpClientFactory httpClientFactory,
        IProviderEgressAuditSink? audit = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _options = options;
        _client = new OpenAICompatibleProviderClient(CreateClientOptions(), httpClientFactory, audit);
    }

    /// <inheritdoc />
    public string ProviderId => "openai-compatible-chat";

    /// <inheritdoc />
    public string ProviderIdentity => _client.ProviderIdentity;

    /// <inheritdoc />
    public async ValueTask<string> CompleteAsync(
        IReadOnlyList<AiMessage> messages,
        string? modelOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ChatCompletionResult result = await CompleteDetailedAsync(
            new ChatCompletionRequest(messages, modelOverride),
            cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(result.Content))
            return result.Content;
        if (result.ToolCalls.Count > 0)
            throw new ProviderRequestException(
                ProviderId,
                ProviderErrorCode.InvalidResponse,
                ProviderSubmissionState.Succeeded);
        throw new ProviderRequestException(
            ProviderId,
            ProviderErrorCode.InvalidResponse,
            ProviderSubmissionState.Succeeded);
    }

    /// <summary>执行一次普通 JSON chat completion 并保留 usage、finish reason 和 tool-call。</summary>
    public async ValueTask<ChatCompletionResult> CompleteDetailedAsync(
        ChatCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateMessages(request.Messages);
        string model = await ResolveModelAsync(request.ModelOverride, cancellationToken).ConfigureAwait(false);
        OpenAiChatCompletionRequest providerRequest = CreateRequest(request, model, stream: false);
        string json = JsonSerializer.Serialize(providerRequest, ServerJsonContext.Default.OpenAiChatCompletionRequest);
        ProviderHttpResponse response = await _client.SendJsonAsync(
            HttpMethod.Post,
            _options.CompletionsPath,
            json,
            "chat_completion",
            cancellationToken).ConfigureAwait(false);

        OpenAiChatCompletionResponse parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(response.Payload, ServerJsonContext.Default.OpenAiChatCompletionResponse)
                ?? throw new JsonException();
        }
        catch (JsonException exception)
        {
            _client.RecordFailure(response, "chat_completion", ProviderErrorCode.ProtocolError, ProviderSubmissionState.Unknown);
            throw new ProviderRequestException(
                ProviderId,
                ProviderErrorCode.ProtocolError,
                ProviderSubmissionState.Unknown,
                innerException: exception);
        }

        OpenAiChatCompletionChoice? choice = parsed.Choices?.FirstOrDefault();
        if (choice?.Message is null)
        {
            _client.RecordFailure(response, "chat_completion", ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
            throw new ProviderRequestException(ProviderId, ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
        }

        IReadOnlyList<ChatToolCall> toolCalls;
        try
        {
            toolCalls = ParseToolCalls(choice.Message.ToolCalls);
        }
        catch (ArgumentException exception)
        {
            _client.RecordFailure(response, "chat_completion", ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
            throw new ProviderRequestException(
                ProviderId,
                ProviderErrorCode.InvalidResponse,
                ProviderSubmissionState.Failed,
                innerException: exception);
        }

        ProviderUsage? usage = ToUsage(parsed.Usage);
        _client.RecordSuccess(response, "chat_completion", usage);
        return new ChatCompletionResult(
            choice.Message.Content,
            choice.FinishReason,
            usage,
            toolCalls,
            parsed.Model ?? model,
            _client.CreateProfileBinding(parsed.Model ?? model, _options.ModelRevision, 0));
    }

    /// <summary>解析 OpenAI-compatible SSE chat completion 流。</summary>
    public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
        ChatCompletionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateMessages(request.Messages);
        string model = await ResolveModelAsync(request.ModelOverride, cancellationToken).ConfigureAwait(false);
        OpenAiChatCompletionRequest providerRequest = CreateRequest(request, model, stream: true);
        string json = JsonSerializer.Serialize(providerRequest, ServerJsonContext.Default.OpenAiChatCompletionRequest);
        ProviderHttpResponse response = await _client.SendJsonAsync(
            HttpMethod.Post,
            _options.CompletionsPath,
            json,
            "chat_stream",
            cancellationToken).ConfigureAwait(false);

        IReadOnlyList<ChatStreamEvent> events;
        try
        {
            events = ParseSse(response.Payload);
        }
        catch (JsonException exception)
        {
            _client.RecordFailure(response, "chat_stream", ProviderErrorCode.ProtocolError, ProviderSubmissionState.Unknown);
            throw new ProviderRequestException(
                ProviderId,
                ProviderErrorCode.ProtocolError,
                ProviderSubmissionState.Unknown,
                innerException: exception);
        }
        catch (ArgumentException exception)
        {
            _client.RecordFailure(response, "chat_stream", ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
            throw new ProviderRequestException(
                ProviderId,
                ProviderErrorCode.InvalidResponse,
                ProviderSubmissionState.Failed,
                innerException: exception);
        }

        ProviderUsage? usage = events.Select(static item => item.Usage).FirstOrDefault(static item => item is not null);
        _client.RecordSuccess(response, "chat_stream", usage);
        foreach (ChatStreamEvent item in events)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return item;
        }
    }

    /// <inheritdoc />
    public async ValueTask<ProviderCapabilityStatus> GetCapabilityStatusAsync(
        CancellationToken cancellationToken = default)
    {
        if (!_client.IsConfigured)
        {
            return new ProviderCapabilityStatus(
                ProviderId,
                ProviderIdentity,
                _client.BaseUrl,
                Configured: false,
                AuthenticationConfigured: _client.AuthenticationConfigured,
                Ready: false,
                ProviderErrorCodes.ToStableCode(ProviderErrorCode.Configuration),
                null,
                CreateProfileBinding());
        }

        try
        {
            ProviderCapabilitySnapshot snapshot = await GetCapabilitySnapshotAsync(cancellationToken).ConfigureAwait(false);
            return new ProviderCapabilityStatus(
                ProviderId,
                ProviderIdentity,
                _client.BaseUrl,
                Configured: true,
                AuthenticationConfigured: _client.AuthenticationConfigured,
                Ready: snapshot.Models.Count > 0,
                snapshot.Models.Count > 0 ? null : ProviderErrorCodes.ToStableCode(ProviderErrorCode.NotFound),
                snapshot,
                CreateProfileBinding());
        }
        catch (ProviderRequestException exception)
        {
            return new ProviderCapabilityStatus(
                ProviderId,
                ProviderIdentity,
                _client.BaseUrl,
                Configured: true,
                AuthenticationConfigured: _client.AuthenticationConfigured,
                Ready: false,
                exception.StableCode,
                null,
                CreateProfileBinding());
        }
    }

    /// <inheritdoc />
    public ProviderCapabilityBinding? CreateProfileBinding()
        => _client.CreateProfileBinding(_options.Model, _options.ModelRevision, 0);

    private async ValueTask<string> ResolveModelAsync(string? requestedModel, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(requestedModel))
            return requestedModel.Trim();
        if (!string.IsNullOrWhiteSpace(_options.Model))
            return _options.Model.Trim();

        ProviderCapabilitySnapshot snapshot = await GetCapabilitySnapshotAsync(cancellationToken).ConfigureAwait(false);
        string? model = snapshot.Models.FirstOrDefault(static item => item.Chat is not ProviderCapabilityState.Unsupported)?.Id;
        if (string.IsNullOrWhiteSpace(model))
            throw new ProviderRequestException(ProviderId, ProviderErrorCode.NotFound, ProviderSubmissionState.NotAttempted);
        return model;
    }

    private async ValueTask<ProviderCapabilitySnapshot> GetCapabilitySnapshotAsync(CancellationToken cancellationToken)
    {
        if (_capabilitySnapshot is not null)
            return _capabilitySnapshot;

        await _capabilityGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_capabilitySnapshot is not null)
                return _capabilitySnapshot;

            ProviderHttpResponse response = await _client.SendJsonAsync(
                HttpMethod.Get,
                _options.ModelsPath,
                null,
                "capability_discovery",
                cancellationToken).ConfigureAwait(false);
            OpenAiModelsResponse parsed;
            try
            {
                parsed = JsonSerializer.Deserialize(response.Payload, ServerJsonContext.Default.OpenAiModelsResponse)
                    ?? throw new JsonException();
            }
            catch (JsonException exception)
            {
                _client.RecordFailure(response, "capability_discovery", ProviderErrorCode.ProtocolError, ProviderSubmissionState.Unknown);
                throw new ProviderRequestException(
                    ProviderId,
                    ProviderErrorCode.ProtocolError,
                    ProviderSubmissionState.Unknown,
                    innerException: exception);
            }

            IReadOnlyList<ProviderModelCapability> models = (parsed.Data ?? [])
                .Where(static item => !string.IsNullOrWhiteSpace(item.Id))
                .Select(ToModelCapability)
                .OrderBy(static item => item.Id, StringComparer.Ordinal)
                .ToArray();
            var snapshot = new ProviderCapabilitySnapshot(
                ProviderId,
                ProviderIdentity,
                _client.BaseUrl ?? string.Empty,
                ComputeSnapshotHash(models),
                DateTimeOffset.UtcNow,
                BuildOperations(models),
                models);
            _client.RecordSuccess(response, "capability_discovery", null);
            _capabilitySnapshot = snapshot;
            return snapshot;
        }
        finally
        {
            _capabilityGate.Release();
        }
    }

    private OpenAiChatCompletionRequest CreateRequest(ChatCompletionRequest request, string model, bool stream)
    {
        IReadOnlyList<OpenAiChatTool>? tools = request.Tools?.Select(tool =>
        {
            if (string.IsNullOrWhiteSpace(tool.Name))
                throw new ArgumentException("Chat tool name cannot be empty.", nameof(request));
            return new OpenAiChatTool(
                "function",
                new OpenAiChatToolFunction(
                    tool.Name.Trim(),
                    tool.Description,
                    ChatToolDefinitionValidation.ParseParameters(tool.ParametersJson)));
        }).ToArray();

        return new OpenAiChatCompletionRequest(
            model,
            request.Messages,
            stream,
            stream && request.IncludeUsage ? new OpenAiStreamOptions(true) : null,
            tools is { Count: > 0 } ? tools : null);
    }

    private static void ValidateMessages(IReadOnlyList<AiMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
            throw new ArgumentException("Chat messages cannot be empty.", nameof(messages));
    }

    private static IReadOnlyList<ChatToolCall> ParseToolCalls(IReadOnlyList<OpenAiChatToolCall>? source)
    {
        if (source is null or { Count: 0 })
            return [];
        var result = new List<ChatToolCall>(source.Count);
        foreach (OpenAiChatToolCall call in source)
        {
            if (call.Function is null || string.IsNullOrWhiteSpace(call.Function.Name))
                throw new ArgumentException("Chat tool call is missing function name.");
            result.Add(new ChatToolCall(
                call.Id,
                call.Function.Name.Trim(),
                call.Function.Arguments ?? string.Empty,
                call.Index ?? result.Count));
        }
        return result;
    }

    private static IReadOnlyList<ChatStreamEvent> ParseSse(string payload)
    {
        var result = new List<ChatStreamEvent>();
        bool done = false;
        string[] lines = payload.Split(['\n'], StringSplitOptions.None);
        foreach (string rawLine in lines)
        {
            string line = rawLine.TrimEnd('\r');
            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;
            string data = line[5..].Trim();
            if (data.Length == 0)
                continue;
            if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
            {
                result.Add(new ChatStreamEvent(null, null, null, [], true));
                done = true;
                break;
            }

            OpenAiChatCompletionChunk chunk = JsonSerializer.Deserialize(
                data,
                ServerJsonContext.Default.OpenAiChatCompletionChunk)
                ?? throw new JsonException();
            OpenAiChatCompletionChoice? choice = chunk.Choices?.FirstOrDefault();
            IReadOnlyList<ChatToolCall> toolCalls = ParseToolCalls(choice?.Delta?.ToolCalls);
            result.Add(new ChatStreamEvent(
                choice?.Delta?.Content,
                choice?.FinishReason,
                ToUsage(chunk.Usage),
                toolCalls,
                false,
                chunk.Model));
        }

        if (!done)
            throw new ArgumentException("Chat SSE stream did not contain [DONE].");
        return result;
    }

    private static ProviderModelCapability ToModelCapability(OpenAiModelItem item)
    {
        OpenAiModelCapabilities capabilities = item.Capabilities ?? new();
        return new ProviderModelCapability(
            item.Id.Trim(),
            string.IsNullOrWhiteSpace(item.DisplayName) ? null : item.DisplayName.Trim(),
            string.IsNullOrWhiteSpace(item.OwnedBy) ? null : item.OwnedBy.Trim(),
            string.IsNullOrWhiteSpace(item.Revision) ? item.Version : item.Revision,
            item.ContextWindow ?? item.MaxContextTokens,
            item.MaxOutputTokens,
            FromNullable(capabilities.Chat),
            FromNullable(capabilities.Stream),
            FromNullable(capabilities.ToolCalls),
            FromNullable(capabilities.Embeddings),
            FromNullable(capabilities.Rerank));
    }

    private ProviderOperationCapabilities BuildOperations(IReadOnlyList<ProviderModelCapability> models)
        => new(
            Aggregate(models.Select(static item => item.Chat)),
            Aggregate(models.Select(static item => item.Stream)),
            Aggregate(models.Select(static item => item.ToolCalls)),
            Aggregate(models.Select(static item => item.Embeddings)),
            Aggregate(models.Select(static item => item.Rerank)),
            models.Select(static item => item.ContextWindow).Where(static value => value is > 0).DefaultIfEmpty().Max(),
            models.Select(static item => item.MaxOutputTokens).Where(static value => value is > 0).DefaultIfEmpty().Max(),
            null,
            _options.ModelRevision);

    private static ProviderCapabilityState Aggregate(IEnumerable<ProviderCapabilityState> values)
    {
        ProviderCapabilityState[] states = values.ToArray();
        if (states.Any(static state => state == ProviderCapabilityState.Supported))
            return ProviderCapabilityState.Supported;
        if (states.Length > 0 && states.All(static state => state == ProviderCapabilityState.Unsupported))
            return ProviderCapabilityState.Unsupported;
        return ProviderCapabilityState.Unknown;
    }

    private static ProviderCapabilityState FromNullable(bool? value)
        => value switch
        {
            true => ProviderCapabilityState.Supported,
            false => ProviderCapabilityState.Unsupported,
            _ => ProviderCapabilityState.Unknown,
        };

    private static string ComputeSnapshotHash(IReadOnlyList<ProviderModelCapability> models)
    {
        string canonical = string.Join('\n', models.Select(static model => string.Join('|',
            model.Id,
            model.Revision,
            model.ContextWindow,
            model.MaxOutputTokens,
            model.Chat,
            model.Stream,
            model.ToolCalls,
            model.Embeddings,
            model.Rerank)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static ProviderUsage? ToUsage(OpenAiUsage? usage)
        => usage is null
            ? null
            : new ProviderUsage(usage.PromptTokens, usage.CompletionTokens, usage.TotalTokens,
                usage.InputTokens, usage.OutputTokens);

    private OpenAICompatibleClientOptions CreateClientOptions()
        => new(
            ProviderId,
            string.Empty,
            _options.Endpoint,
            _options.BaseUrl,
            _options.ApiPath,
            _options.ApiKey,
            _options.Model,
            _options.ModelRevision,
            0,
            EmbeddingNormalization.None,
            _options.DataEgressMode,
            _options.DataEgressTarget,
            _options.AuditRequired,
            _options.TimeoutSeconds,
            _options.MaxRequestBytes,
            _options.MaxResponseBytes,
            _options.MaxConcurrency,
            _options.MaxRetries,
            _options.RetryDelayMilliseconds);
}
