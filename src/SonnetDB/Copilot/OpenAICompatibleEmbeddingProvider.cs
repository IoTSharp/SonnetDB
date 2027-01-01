using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SonnetDB.Configuration;
using SonnetDB.Json;
using SonnetDB.SemanticContent;

namespace SonnetDB.Copilot;

/// <summary>
/// 基于 OpenAI-compatible 协议的 embedding provider。
/// 支持 /models 能力发现、批量输入、维度/有限值/归一化校验和脱敏外发审计。
/// </summary>
public sealed class OpenAICompatibleEmbeddingProvider : IEmbeddingProvider, IProviderCapabilitySource
{
    private readonly CopilotEmbeddingOptions _options;
    private readonly OpenAICompatibleProviderClient _client;
    private readonly OpenAICompatibleProviderClient _governedClient;
    private readonly SemaphoreSlim _capabilityGate = new(1, 1);
    private ProviderCapabilitySnapshot? _capabilitySnapshot;

    /// <summary>创建 OpenAI-compatible embedding provider。</summary>
    public OpenAICompatibleEmbeddingProvider(
        CopilotEmbeddingOptions options,
        IHttpClientFactory httpClientFactory,
        IProviderEgressAuditSink? audit = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _options = options;
        _client = new OpenAICompatibleProviderClient(CreateClientOptions(string.Empty), httpClientFactory, audit);
        _governedClient = new OpenAICompatibleProviderClient(CreateClientOptions("copilot-rag-embedding"), httpClientFactory, audit);
    }

    /// <inheritdoc />
    public string ProviderId => "openai-compatible-embedding";

    /// <inheritdoc />
    public string ProviderIdentity => _client.ProviderIdentity;

    /// <inheritdoc />
    public async ValueTask<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<float[]> result = await EmbedBatchCoreAsync([text], governed: false, cancellationToken).ConfigureAwait(false);
        return result[0];
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<float[]>> EmbedBatchAsync(
        IReadOnlyList<string> texts,
        CancellationToken cancellationToken = default)
        => EmbedBatchCoreAsync(texts, governed: false, cancellationToken);

    /// <summary>供 RAG ingestion 使用的受治理单条调用入口。</summary>
    internal async ValueTask<float[]> EmbedGovernedAsync(string text, CancellationToken cancellationToken)
    {
        IReadOnlyList<float[]> result = await EmbedBatchCoreAsync([text], governed: true, cancellationToken).ConfigureAwait(false);
        return result[0];
    }

    /// <inheritdoc />
    public async ValueTask<ProviderCapabilityStatus> GetCapabilityStatusAsync(CancellationToken cancellationToken = default)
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
                Ready: true,
                null,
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
        => _client.CreateProfileBinding(
            _options.Model,
            _options.ModelRevision,
            _options.Dimensions);

    private async ValueTask<IReadOnlyList<float[]>> EmbedBatchCoreAsync(
        IReadOnlyList<string> texts,
        bool governed,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (texts.Count is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(texts), "Embedding batch must contain 1 to 128 items.");
        for (int index = 0; index < texts.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(texts[index]))
                throw new ArgumentException("Embedding input cannot be empty.", nameof(texts));
        }

        string model = await ResolveModelAsync(cancellationToken).ConfigureAwait(false);
        var request = texts.Count == 1
            ? new OpenAiEmbeddingSingleRequest(model, texts[0], _options.Dimensions > 0 ? _options.Dimensions : null)
            : null;
        string json = request is not null
            ? JsonSerializer.Serialize(request, ServerJsonContext.Default.OpenAiEmbeddingSingleRequest)
            : JsonSerializer.Serialize(
                new OpenAiEmbeddingBatchRequest(model, texts, _options.Dimensions > 0 ? _options.Dimensions : null),
                ServerJsonContext.Default.OpenAiEmbeddingBatchRequest);
        OpenAICompatibleProviderClient client = governed ? _governedClient : _client;
        ProviderHttpResponse response = await client.SendJsonAsync(
            HttpMethod.Post,
            _options.EmbeddingsPath,
            json,
            "embedding",
            cancellationToken).ConfigureAwait(false);

        OpenAiEmbeddingResponse parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(response.Payload, ServerJsonContext.Default.OpenAiEmbeddingResponse)
                ?? throw new JsonException();
        }
        catch (JsonException exception)
        {
            client.RecordFailure(response, "embedding", ProviderErrorCode.ProtocolError, ProviderSubmissionState.Unknown);
            throw new ProviderRequestException(
                ProviderId,
                ProviderErrorCode.ProtocolError,
                ProviderSubmissionState.Unknown,
                innerException: exception);
        }

        if (parsed.Data is null || parsed.Data.Count != texts.Count)
        {
            client.RecordFailure(response, "embedding", ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
            throw new ProviderRequestException(ProviderId, ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
        }

        var vectors = new float[texts.Count][];
        int? discoveredDimensions = null;
        for (int responseIndex = 0; responseIndex < parsed.Data.Count; responseIndex++)
        {
            OpenAiEmbeddingItem item = parsed.Data[responseIndex];
            if (item.Embedding is null || item.Embedding.Length == 0)
            {
                client.RecordFailure(response, "embedding", ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
                throw new ProviderRequestException(ProviderId, ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
            }
            int index = item.Index ?? responseIndex;
            if (index < 0 || index >= vectors.Length || vectors[index] is not null)
            {
                client.RecordFailure(response, "embedding", ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
                throw new ProviderRequestException(ProviderId, ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
            }
            try
            {
                vectors[index] = ValidateVector(item.Embedding, ref discoveredDimensions);
            }
            catch (ProviderRequestException)
            {
                client.RecordFailure(response, "embedding", ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
                throw;
            }
        }

        if (vectors.Any(static vector => vector is null))
        {
            client.RecordFailure(response, "embedding", ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
            throw new ProviderRequestException(ProviderId, ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
        }

        if (!string.IsNullOrWhiteSpace(parsed.Model)
            && !string.Equals(parsed.Model, model, StringComparison.Ordinal))
        {
            client.RecordFailure(response, "embedding", ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
            throw new ProviderRequestException(ProviderId, ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
        }

        client.RecordSuccess(response, "embedding", ToUsage(parsed.Usage));
        return vectors;
    }

    private async ValueTask<string> ResolveModelAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_options.Model))
            return _options.Model.Trim();

        ProviderCapabilitySnapshot snapshot = await GetCapabilitySnapshotAsync(cancellationToken).ConfigureAwait(false);
        string? model = snapshot.Models.FirstOrDefault(static item => item.Id.Length > 0)?.Id;
        if (string.IsNullOrWhiteSpace(model))
            throw new ProviderRequestException(ProviderId, ProviderErrorCode.Configuration, ProviderSubmissionState.NotAttempted);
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

    private float[] ValidateVector(float[] source, ref int? discoveredDimensions)
    {
        if (_options.Dimensions > 0 && source.Length != _options.Dimensions)
            throw new ProviderRequestException(ProviderId, ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
        discoveredDimensions ??= source.Length;
        if (discoveredDimensions != source.Length)
            throw new ProviderRequestException(ProviderId, ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);

        var vector = new float[source.Length];
        double squaredNorm = 0;
        for (int index = 0; index < source.Length; index++)
        {
            float value = source[index];
            if (!float.IsFinite(value))
                throw new ProviderRequestException(ProviderId, ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
            vector[index] = value;
            squaredNorm += (double)value * value;
        }

        if (_options.Normalization == EmbeddingNormalization.L2)
        {
            if (squaredNorm <= 0 || !double.IsFinite(squaredNorm))
                throw new ProviderRequestException(ProviderId, ProviderErrorCode.InvalidResponse, ProviderSubmissionState.Failed);
            if (Math.Abs(squaredNorm - 1) > 0.001)
            {
                float scale = (float)(1d / Math.Sqrt(squaredNorm));
                for (int index = 0; index < vector.Length; index++)
                    vector[index] *= scale;
            }
        }
        return vector;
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
            _options.Dimensions > 0 ? _options.Dimensions : null,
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

    private OpenAICompatibleClientOptions CreateClientOptions(string httpClientName)
        => new(
            ProviderId,
            httpClientName,
            _options.Endpoint,
            _options.BaseUrl,
            _options.ApiPath,
            _options.ApiKey,
            _options.Model,
            _options.ModelRevision,
            _options.Dimensions,
            _options.Normalization,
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
