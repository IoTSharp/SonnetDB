using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using SonnetDB.Contracts;
using SonnetDB.SemanticContent;

namespace SonnetDB.Copilot;

/// <summary>provider 对某项能力的已观察状态。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProviderCapabilityState>))]
public enum ProviderCapabilityState : byte
{
    /// <summary>服务端没有足够信息判断。</summary>
    Unknown = 0,
    /// <summary>服务端明确或合同上支持。</summary>
    Supported = 1,
    /// <summary>服务端明确不支持。</summary>
    Unsupported = 2,
}

/// <summary>一次外发调用的稳定错误分类。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProviderErrorCode>))]
public enum ProviderErrorCode : byte
{
    /// <summary>没有错误。</summary>
    None = 0,
    /// <summary>本地配置无效或缺失。</summary>
    Configuration = 1,
    /// <summary>外发策略拒绝调用。</summary>
    EgressDenied = 2,
    /// <summary>认证失败。</summary>
    Unauthorized = 3,
    /// <summary>权限不足。</summary>
    Forbidden = 4,
    /// <summary>路径或模型不存在。</summary>
    NotFound = 5,
    /// <summary>上游返回请求超时。</summary>
    RequestTimeout = 6,
    /// <summary>上游限流。</summary>
    RateLimited = 7,
    /// <summary>上游服务端错误。</summary>
    ServerError = 8,
    /// <summary>协议 JSON 或 SSE 格式错误。</summary>
    ProtocolError = 9,
    /// <summary>响应结构或向量内容不符合合同。</summary>
    InvalidResponse = 10,
    /// <summary>调用方取消。</summary>
    Cancelled = 11,
    /// <summary>本地预算超时。</summary>
    TimedOut = 12,
    /// <summary>连接中断，提交结果未知。</summary>
    ConnectionInterrupted = 13,
    /// <summary>请求或响应超出预算。</summary>
    BudgetExceeded = 14,
    /// <summary>响应体超过配置上限。</summary>
    ResponseTooLarge = 15,
    /// <summary>请求体超过配置上限。</summary>
    RequestTooLarge = 16,
    /// <summary>调用已发送但无法确认远端是否处理。</summary>
    UnknownOutcome = 17,
    /// <summary>provider 当前不可用。</summary>
    ProviderUnavailable = 18,
}

/// <summary>一次请求在远端的提交结果状态。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProviderSubmissionState>))]
public enum ProviderSubmissionState : byte
{
    /// <summary>尚未尝试发送。</summary>
    NotAttempted = 0,
    /// <summary>已开始发送或等待响应。</summary>
    InFlight = 1,
    /// <summary>已收到并校验成功响应。</summary>
    Succeeded = 2,
    /// <summary>收到明确失败终态。</summary>
    Failed = 3,
    /// <summary>调用方取消。</summary>
    Cancelled = 4,
    /// <summary>本地超时。</summary>
    TimedOut = 5,
    /// <summary>请求可能已到达远端，结果无法确认。</summary>
    Unknown = 6,
}

/// <summary>上游返回的 token usage，缺失字段保持未知。</summary>
public sealed record ProviderUsage(
    int? PromptTokens = null,
    int? CompletionTokens = null,
    int? TotalTokens = null,
    int? InputTokens = null,
    int? OutputTokens = null);

/// <summary>OpenAI-compatible chat 工具声明。</summary>
public sealed record ChatToolDefinition(
    string Name,
    string? Description = null,
    string? ParametersJson = null);

/// <summary>模型返回的工具调用。</summary>
public sealed record ChatToolCall(
    string? Id,
    string Name,
    string ArgumentsJson,
    int Index = 0);

/// <summary>typed chat completion 请求。</summary>
public sealed record ChatCompletionRequest(
    IReadOnlyList<AiMessage> Messages,
    string? ModelOverride = null,
    IReadOnlyList<ChatToolDefinition>? Tools = null,
    bool Stream = false,
    bool IncludeUsage = true);

/// <summary>typed chat completion 结果。</summary>
public sealed record ChatCompletionResult(
    string? Content,
    string? FinishReason,
    ProviderUsage? Usage,
    IReadOnlyList<ChatToolCall> ToolCalls,
    string? Model,
    ProviderCapabilityBinding? ProviderBinding = null);

/// <summary>一个已解析的 SSE chat 事件。</summary>
public sealed record ChatStreamEvent(
    string? DeltaText,
    string? FinishReason,
    ProviderUsage? Usage,
    IReadOnlyList<ChatToolCall> ToolCalls,
    bool Done,
    string? Model = null);

/// <summary>单个模型在 OpenAI-compatible /models 中暴露的稳定能力摘要。</summary>
public sealed record ProviderModelCapability(
    string Id,
    string? DisplayName,
    string? OwnedBy,
    string? Revision,
    int? ContextWindow,
    int? MaxOutputTokens,
    ProviderCapabilityState Chat,
    ProviderCapabilityState Stream,
    ProviderCapabilityState ToolCalls,
    ProviderCapabilityState Embeddings,
    ProviderCapabilityState Rerank);

/// <summary>一次能力发现的操作级摘要。</summary>
public sealed record ProviderOperationCapabilities(
    ProviderCapabilityState Chat,
    ProviderCapabilityState Stream,
    ProviderCapabilityState ToolCalls,
    ProviderCapabilityState Embeddings,
    ProviderCapabilityState Rerank,
    int? ContextWindow = null,
    int? MaxOutputTokens = null,
    int? Dimensions = null,
    string? Revision = null);

/// <summary>provider 能力发现快照，不保存认证信息或调用正文。</summary>
public sealed record ProviderCapabilitySnapshot(
    string ProviderId,
    string ProviderIdentity,
    string BaseUrl,
    string SnapshotHash,
    DateTimeOffset DiscoveredUtc,
    ProviderOperationCapabilities Operations,
    IReadOnlyList<ProviderModelCapability> Models);

/// <summary>provider capability/status typed 结果。</summary>
public sealed record ProviderCapabilityStatus(
    string ProviderId,
    string ProviderIdentity,
    string? BaseUrl,
    bool Configured,
    bool AuthenticationConfigured,
    bool Ready,
    string? ErrorCode,
    ProviderCapabilitySnapshot? Capabilities,
    ProviderCapabilityBinding? ProfileBinding);

/// <summary>provider 调用异常。Message 只包含稳定分类，不包含密钥、正文或上游响应。</summary>
public sealed class ProviderRequestException : InvalidOperationException
{
    /// <summary>创建稳定 provider 调用异常。</summary>
    public ProviderRequestException(
        string providerId,
        ProviderErrorCode errorCode,
        ProviderSubmissionState submissionState,
        bool canRetry = false,
        HttpStatusCode? statusCode = null,
        Exception? innerException = null)
        : base($"Provider '{providerId}' request failed with code '{ProviderErrorCodes.ToStableCode(errorCode)}'.", innerException)
    {
        ProviderId = providerId;
        ErrorCode = errorCode;
        SubmissionState = submissionState;
        CanRetry = canRetry;
        StatusCode = statusCode;
    }

    /// <summary>provider 身份。</summary>
    public string ProviderId { get; }

    /// <summary>稳定错误分类。</summary>
    public ProviderErrorCode ErrorCode { get; }

    /// <summary>远端提交状态。</summary>
    public ProviderSubmissionState SubmissionState { get; }

    /// <summary>调用方是否可以根据合同安全重试。</summary>
    public bool CanRetry { get; }

    /// <summary>HTTP 状态码，协议错误或连接失败时为空。</summary>
    public HttpStatusCode? StatusCode { get; }

    /// <summary>稳定字符串错误码。</summary>
    public string StableCode => ProviderErrorCodes.ToStableCode(ErrorCode);
}

/// <summary>稳定 provider 错误码映射。</summary>
public static class ProviderErrorCodes
{
    /// <summary>把错误枚举映射到 API/审计使用的 snake_case 字符串。</summary>
    public static string ToStableCode(ProviderErrorCode code) => code switch
    {
        ProviderErrorCode.None => "none",
        ProviderErrorCode.Configuration => "provider_configuration",
        ProviderErrorCode.EgressDenied => "provider_egress_denied",
        ProviderErrorCode.Unauthorized => "provider_unauthorized",
        ProviderErrorCode.Forbidden => "provider_forbidden",
        ProviderErrorCode.NotFound => "provider_not_found",
        ProviderErrorCode.RequestTimeout => "provider_request_timeout",
        ProviderErrorCode.RateLimited => "provider_rate_limited",
        ProviderErrorCode.ServerError => "provider_server_error",
        ProviderErrorCode.ProtocolError => "provider_protocol_error",
        ProviderErrorCode.InvalidResponse => "provider_invalid_response",
        ProviderErrorCode.Cancelled => "provider_cancelled",
        ProviderErrorCode.TimedOut => "provider_timed_out",
        ProviderErrorCode.ConnectionInterrupted => "provider_connection_interrupted",
        ProviderErrorCode.BudgetExceeded => "provider_budget_exceeded",
        ProviderErrorCode.ResponseTooLarge => "provider_response_too_large",
        ProviderErrorCode.RequestTooLarge => "provider_request_too_large",
        ProviderErrorCode.UnknownOutcome => "provider_unknown_outcome",
        ProviderErrorCode.ProviderUnavailable => "provider_unavailable",
        _ => "provider_unknown_error",
    };
}

/// <summary>能够返回 provider 能力和安全 profile binding 的实现。</summary>
public interface IProviderCapabilitySource
{
    /// <summary>provider 稳定 ID。</summary>
    string ProviderId { get; }

    /// <summary>不含凭据的 provider identity。</summary>
    string ProviderIdentity { get; }

    /// <summary>获取或缓存能力发现状态。</summary>
    ValueTask<ProviderCapabilityStatus> GetCapabilityStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>生成可持久化到 embedding profile 的配置/能力绑定。</summary>
    ProviderCapabilityBinding? CreateProfileBinding();
}

/// <summary>Copilot OpenAI-compatible provider 的管理状态与脱敏审计响应。</summary>
public sealed record CopilotProviderStatusResponse(
    ProviderCapabilityStatus Chat,
    ProviderCapabilityStatus Embedding,
    IReadOnlyList<ProviderEgressAuditEntry> Audit);

/// <summary>验证 typed tool schema JSON 是否为合法 JSON 对象。</summary>
internal static class ChatToolDefinitionValidation
{
    internal static JsonElement? ParseParameters(string? parametersJson)
    {
        if (string.IsNullOrWhiteSpace(parametersJson))
            return null;

        using var document = JsonDocument.Parse(parametersJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Chat tool parameters must be a JSON object.", nameof(parametersJson));
        return document.RootElement.Clone();
    }
}
