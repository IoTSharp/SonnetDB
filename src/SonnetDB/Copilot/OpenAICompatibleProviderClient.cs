using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using SonnetDB.SemanticContent;

namespace SonnetDB.Copilot;

internal sealed record OpenAICompatibleClientOptions(
    string ProviderId,
    string HttpClientName,
    string? Endpoint,
    string? BaseUrl,
    string? ApiPath,
    string? ApiKey,
    string? Model,
    string? Revision,
    int Dimensions,
    EmbeddingNormalization Normalization,
    SemanticDataEgressMode EgressMode,
    string? EgressTarget,
    bool AuditRequired,
    int TimeoutSeconds,
    int MaxRequestBytes,
    int MaxResponseBytes,
    int MaxConcurrency,
    int MaxRetries,
    int RetryDelayMilliseconds);

internal sealed record ProviderHttpResponse(
    Guid CallId,
    DateTimeOffset StartedUtc,
    string RequestSummaryHash,
    int RequestBytes,
    int ResponseBytes,
    HttpStatusCode StatusCode,
    string Payload);

/// <summary>
/// OpenAI-compatible HTTP surface 的共用安全边界。
/// 它负责 URL 兼容、认证头、请求/响应预算、并发、取消、错误分类和脱敏审计。
/// </summary>
internal sealed class OpenAICompatibleProviderClient
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IProviderEgressAuditSink _audit;
    private readonly OpenAICompatibleClientOptions _options;
    private readonly SemaphoreSlim _concurrency;
    private readonly Uri? _baseUri;
    private readonly string? _configurationError;

    internal OpenAICompatibleProviderClient(
        OpenAICompatibleClientOptions options,
        IHttpClientFactory httpClientFactory,
        IProviderEgressAuditSink? audit = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _options = options;
        _httpClientFactory = httpClientFactory;
        _audit = audit ?? new InMemoryProviderEgressAuditSink(256);
        _concurrency = new SemaphoreSlim(ValidatePositive(options.MaxConcurrency, 8), ValidatePositive(options.MaxConcurrency, 8));
        (_baseUri, _configurationError) = CreateBaseUri(options.Endpoint, options.BaseUrl, options.ApiPath);
        ProviderIdentity = _baseUri?.AbsoluteUri ?? $"{options.ProviderId}:unconfigured";
        ConfigurationSnapshotHash = ComputeConfigurationSnapshotHash();
    }

    internal string ProviderId => _options.ProviderId;

    internal string ProviderIdentity { get; }

    internal string? BaseUrl => _baseUri?.AbsoluteUri;

    internal bool IsConfigured => _baseUri is not null && string.IsNullOrWhiteSpace(_configurationError);

    internal bool AuthenticationConfigured => !string.IsNullOrWhiteSpace(_options.ApiKey);

    internal string? ConfigurationError => _configurationError;

    internal string ConfigurationSnapshotHash { get; }

    internal Uri BuildUri(string path)
    {
        EnsureConfigured();
        if (string.IsNullOrWhiteSpace(path) || path.Contains('?', StringComparison.Ordinal)
            || path.Contains('#', StringComparison.Ordinal))
        {
            throw new ProviderRequestException(
                ProviderId,
                ProviderErrorCode.Configuration,
                ProviderSubmissionState.NotAttempted);
        }

        string relative = path.TrimStart('/');
        return new Uri(_baseUri!, relative);
    }

    internal ProviderCapabilityBinding? CreateProfileBinding(string? model, string? revision, int dimensions)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(revision) || dimensions <= 0)
            return null;
        return new ProviderCapabilityBinding(
            ProviderIdentity,
            ConfigurationSnapshotHash,
            model.Trim(),
            revision.Trim(),
            dimensions);
    }

    internal async ValueTask<ProviderHttpResponse> SendJsonAsync(
        HttpMethod method,
        string path,
        string? requestJson,
        string operation,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        if (!Enum.IsDefined(_options.EgressMode))
            throw new ProviderRequestException(ProviderId, ProviderErrorCode.Configuration, ProviderSubmissionState.NotAttempted);

        byte[] requestBytes = requestJson is null ? Array.Empty<byte>() : StrictUtf8.GetBytes(requestJson);
        if (requestBytes.Length > ValidatePositive(_options.MaxRequestBytes, 1_048_576))
            throw new ProviderRequestException(ProviderId, ProviderErrorCode.RequestTooLarge, ProviderSubmissionState.NotAttempted);

        var callId = Guid.NewGuid();
        var startedUtc = DateTimeOffset.UtcNow;
        string requestHash = Convert.ToHexString(SHA256.HashData(requestBytes));
        EnsureEgressAllowed(callId, startedUtc, operation, requestBytes.Length, requestHash);

        try
        {
            await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            ProviderErrorCode code = cancellationToken.IsCancellationRequested
                ? ProviderErrorCode.Cancelled
                : ProviderErrorCode.TimedOut;
            ProviderSubmissionState state = cancellationToken.IsCancellationRequested
                ? ProviderSubmissionState.Cancelled
                : ProviderSubmissionState.TimedOut;
            throw new ProviderRequestException(ProviderId, code, state, innerException: exception);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(ValidatePositive(_options.TimeoutSeconds, 60)));
        var started = new ProviderEgressAuditEntry(
            callId,
            startedUtc,
            ProviderId,
            ProviderIdentity,
            operation,
            _options.Model,
            requestBytes.Length,
            requestHash,
            null,
            null,
            _options.EgressMode,
            "started",
            ProviderErrorCode.None,
            ProviderSubmissionState.InFlight,
            0);
        _audit.Record(started);

        try
        {
            using var request = new HttpRequestMessage(method, BuildUri(path));
            if (requestJson is not null)
                request.Content = new ByteArrayContent(requestBytes);
            if (request.Content is not null)
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            if (!string.IsNullOrWhiteSpace(_options.ApiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);

            HttpClient client = _httpClientFactory.CreateClient(_options.HttpClientName);
            using HttpResponseMessage response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _ = await ReadBoundedResponseAsync(response.Content, deadline.Token).ConfigureAwait(false);
                ProviderRequestException exception = CreateHttpException(response.StatusCode);
                RecordFailure(started, exception, null, null);
                throw exception;
            }

            (string payload, int responseBytes) = await ReadBoundedResponseAsync(response.Content, deadline.Token)
                .ConfigureAwait(false);
            return new ProviderHttpResponse(
                callId,
                startedUtc,
                requestHash,
                requestBytes.Length,
                responseBytes,
                response.StatusCode,
                payload);
        }
        catch (ProviderRequestException exception)
        {
            RecordFailure(started, exception, null, null);
            throw;
        }
        catch (OperationCanceledException exception)
        {
            ProviderErrorCode code = cancellationToken.IsCancellationRequested
                ? ProviderErrorCode.Cancelled
                : ProviderErrorCode.TimedOut;
            ProviderSubmissionState state = cancellationToken.IsCancellationRequested
                ? ProviderSubmissionState.Cancelled
                : ProviderSubmissionState.TimedOut;
            var classified = new ProviderRequestException(ProviderId, code, state, innerException: exception);
            RecordFailure(started, classified, null, null);
            throw classified;
        }
        catch (HttpRequestException exception)
        {
            var classified = new ProviderRequestException(
                ProviderId,
                ProviderErrorCode.ConnectionInterrupted,
                ProviderSubmissionState.Unknown,
                canRetry: false,
                innerException: exception);
            RecordFailure(started, classified, null, null);
            throw classified;
        }
        catch (Exception exception) when (exception is InvalidDataException or DecoderFallbackException)
        {
            var classified = new ProviderRequestException(
                ProviderId,
                ProviderErrorCode.ProtocolError,
                ProviderSubmissionState.Unknown,
                innerException: exception);
            RecordFailure(started, classified, null, null);
            throw classified;
        }
        finally
        {
            _concurrency.Release();
        }
    }

    internal void RecordSuccess(ProviderHttpResponse response, string operation, ProviderUsage? usage)
        => RecordTerminal(
            response.CallId,
            response.StartedUtc,
            operation,
            _options.Model,
            response.RequestBytes,
            response.RequestSummaryHash,
            response.ResponseBytes,
            usage,
            "succeeded",
            ProviderErrorCode.None,
            ProviderSubmissionState.Succeeded);

    internal void RecordFailure(
        ProviderHttpResponse response,
        string operation,
        ProviderErrorCode errorCode,
        ProviderSubmissionState submissionState)
        => RecordTerminal(
            response.CallId,
            response.StartedUtc,
            operation,
            _options.Model,
            response.RequestBytes,
            response.RequestSummaryHash,
            response.ResponseBytes,
            null,
            "failed",
            errorCode,
            submissionState);

    private void EnsureConfigured()
    {
        if (!IsConfigured)
            throw new ProviderRequestException(ProviderId, ProviderErrorCode.Configuration, ProviderSubmissionState.NotAttempted);
    }

    private void EnsureEgressAllowed(
        Guid callId,
        DateTimeOffset startedUtc,
        string operation,
        int requestBytes,
        string requestHash)
    {
        if (_options.EgressMode == SemanticDataEgressMode.LocalOnly
            || !string.IsNullOrWhiteSpace(_options.EgressTarget)
                && !string.Equals(_options.EgressTarget, ProviderIdentity, StringComparison.Ordinal)
                && !string.Equals(_options.EgressTarget, BaseUrl, StringComparison.Ordinal))
        {
            var exception = new ProviderRequestException(
                ProviderId,
                ProviderErrorCode.EgressDenied,
                ProviderSubmissionState.NotAttempted);
            RecordTerminal(
                callId,
                startedUtc,
                operation,
                _options.Model,
                requestBytes,
                requestHash,
                null,
                null,
                "denied",
                exception.ErrorCode,
                exception.SubmissionState);
            throw exception;
        }
    }

    private async ValueTask<(string Text, int Bytes)> ReadBoundedResponseAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        int maximum = ValidatePositive(_options.MaxResponseBytes, 4 * 1024 * 1024);
        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream(Math.Min(maximum, 64 * 1024));
        byte[] rented = ArrayPool<byte>.Shared.Rent(Math.Min(16 * 1024, maximum));
        int total = 0;
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(rented.AsMemory(0, rented.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                total = checked(total + read);
                if (total > maximum)
                    throw new ProviderRequestException(
                        ProviderId,
                        ProviderErrorCode.ResponseTooLarge,
                        ProviderSubmissionState.Unknown);
                buffer.Write(rented, 0, read);
            }

            return (StrictUtf8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length)), total);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private ProviderRequestException CreateHttpException(HttpStatusCode statusCode)
    {
        ProviderErrorCode code = statusCode switch
        {
            HttpStatusCode.Unauthorized => ProviderErrorCode.Unauthorized,
            HttpStatusCode.Forbidden => ProviderErrorCode.Forbidden,
            HttpStatusCode.NotFound => ProviderErrorCode.NotFound,
            HttpStatusCode.RequestTimeout => ProviderErrorCode.RequestTimeout,
            (HttpStatusCode)429 => ProviderErrorCode.RateLimited,
            _ when (int)statusCode >= 500 => ProviderErrorCode.ServerError,
            _ => ProviderErrorCode.ProviderUnavailable,
        };
        bool canRetry = statusCode == HttpStatusCode.RequestTimeout
            || statusCode == (HttpStatusCode)429
            || (int)statusCode >= 500;
        return new ProviderRequestException(
            ProviderId,
            code,
            ProviderSubmissionState.Failed,
            canRetry,
            statusCode);
    }

    private void RecordFailure(
        ProviderEgressAuditEntry started,
        ProviderRequestException exception,
        int? responseBytes,
        ProviderUsage? usage)
        => RecordTerminal(
            started.CallId,
            started.StartedUtc,
            started.Operation,
            started.Model,
            started.RequestBytes,
            started.RequestSummaryHash,
            responseBytes,
            usage,
            "failed",
            exception.ErrorCode,
            exception.SubmissionState);

    private void RecordTerminal(
        Guid callId,
        DateTimeOffset startedUtc,
        string operation,
        string? model,
        int requestBytes,
        string requestHash,
        int? responseBytes,
        ProviderUsage? usage,
        string status,
        ProviderErrorCode errorCode,
        ProviderSubmissionState submissionState)
    {
        _audit.Record(new ProviderEgressAuditEntry(
            callId,
            startedUtc,
            ProviderId,
            ProviderIdentity,
            operation,
            model,
            requestBytes,
            requestHash,
            responseBytes,
            usage,
            _options.EgressMode,
            status,
            errorCode,
            submissionState,
            (long)(DateTimeOffset.UtcNow - startedUtc).TotalMilliseconds));
    }

    private string ComputeConfigurationSnapshotHash()
    {
        string canonical = string.Join('|',
            ProviderId,
            ProviderIdentity,
            _options.Model ?? string.Empty,
            _options.Revision ?? string.Empty,
            _options.Dimensions.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _options.Normalization.ToString(),
            _options.EgressMode.ToString());
        return Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(canonical)));
    }

    private static int ValidatePositive(int value, int fallback)
        => value > 0 ? value : fallback;

    internal static (Uri? Uri, string? Error) CreateBaseUri(string? endpoint, string? baseUrl, string? apiPath)
    {
        string? raw = string.IsNullOrWhiteSpace(baseUrl) ? endpoint : baseUrl;
        if (string.IsNullOrWhiteSpace(raw)
            || !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out Uri? parsed)
            || parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || !string.IsNullOrEmpty(parsed.Query)
            || !string.IsNullOrEmpty(parsed.Fragment))
        {
            return (null, "endpoint_invalid");
        }

        string currentPath = parsed.AbsolutePath.Trim('/');
        string requestedPath = apiPath?.Trim('/') ?? string.Empty;
        if (!string.IsNullOrEmpty(requestedPath)
            && !currentPath.Equals(requestedPath, StringComparison.OrdinalIgnoreCase)
            && !currentPath.EndsWith('/' + requestedPath, StringComparison.OrdinalIgnoreCase))
        {
            currentPath = string.IsNullOrEmpty(currentPath)
                ? requestedPath
                : currentPath + '/' + requestedPath;
        }

        var builder = new UriBuilder(parsed)
        {
            Path = string.IsNullOrEmpty(currentPath) ? "/" : '/' + currentPath.Trim('/') + '/',
            Query = string.Empty,
            Fragment = string.Empty,
            UserName = string.Empty,
            Password = string.Empty,
        };
        return (builder.Uri, null);
    }
}
