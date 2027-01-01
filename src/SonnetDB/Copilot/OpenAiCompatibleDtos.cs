using System.Text.Json;
using System.Text.Json.Serialization;
using SonnetDB.Contracts;

namespace SonnetDB.Copilot;

// Compatibility DTO retained for the legacy provider path.
internal sealed record OpenAiEmbeddingRequest(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("input")] string Input);

internal sealed record OpenAiEmbeddingSingleRequest(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("input")] string Input,
    [property: JsonPropertyName("dimensions")] int? Dimensions = null);

internal sealed record OpenAiEmbeddingBatchRequest(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("input")] IReadOnlyList<string> Input,
    [property: JsonPropertyName("dimensions")] int? Dimensions = null);

internal sealed record OpenAiEmbeddingResponse(
    [property: JsonPropertyName("data")] List<OpenAiEmbeddingItem>? Data,
    [property: JsonPropertyName("model")] string? Model = null,
    [property: JsonPropertyName("usage")] OpenAiUsage? Usage = null);

internal sealed record OpenAiEmbeddingItem(
    [property: JsonPropertyName("embedding")] float[]? Embedding,
    [property: JsonPropertyName("index")] int? Index = null,
    [property: JsonPropertyName("object")] string? Object = null);

internal sealed record OpenAiUsage(
    [property: JsonPropertyName("prompt_tokens")] int? PromptTokens = null,
    [property: JsonPropertyName("completion_tokens")] int? CompletionTokens = null,
    [property: JsonPropertyName("total_tokens")] int? TotalTokens = null,
    [property: JsonPropertyName("input_tokens")] int? InputTokens = null,
    [property: JsonPropertyName("output_tokens")] int? OutputTokens = null);

internal sealed record OpenAiChatCompletionRequest(
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("messages")] IReadOnlyList<AiMessage> Messages,
    [property: JsonPropertyName("stream")] bool Stream,
    [property: JsonPropertyName("stream_options")] OpenAiStreamOptions? StreamOptions = null,
    [property: JsonPropertyName("tools")] IReadOnlyList<OpenAiChatTool>? Tools = null);

internal sealed record OpenAiStreamOptions(
    [property: JsonPropertyName("include_usage")] bool IncludeUsage);

internal sealed record OpenAiChatTool(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] OpenAiChatToolFunction Function);

internal sealed record OpenAiChatToolFunction(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("parameters")] JsonElement? Parameters = null);

internal sealed record OpenAiChatCompletionResponse(
    [property: JsonPropertyName("choices")] List<OpenAiChatCompletionChoice>? Choices,
    [property: JsonPropertyName("model")] string? Model = null,
    [property: JsonPropertyName("usage")] OpenAiUsage? Usage = null);

internal sealed record OpenAiChatCompletionChunk(
    [property: JsonPropertyName("choices")] List<OpenAiChatCompletionChoice>? Choices,
    [property: JsonPropertyName("model")] string? Model = null,
    [property: JsonPropertyName("usage")] OpenAiUsage? Usage = null);

internal sealed record OpenAiChatCompletionChoice(
    [property: JsonPropertyName("message")] OpenAiChatCompletionMessage? Message = null,
    [property: JsonPropertyName("delta")] OpenAiChatCompletionMessage? Delta = null,
    [property: JsonPropertyName("finish_reason")] string? FinishReason = null,
    [property: JsonPropertyName("index")] int? Index = null);

internal sealed record OpenAiChatCompletionMessage(
    [property: JsonPropertyName("role")] string? Role = null,
    [property: JsonPropertyName("content")] string? Content = null,
    [property: JsonPropertyName("tool_calls")] List<OpenAiChatToolCall>? ToolCalls = null);

internal sealed record OpenAiChatToolCall(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("function")] OpenAiChatToolFunctionCall? Function = null,
    [property: JsonPropertyName("index")] int? Index = null);

internal sealed record OpenAiChatToolFunctionCall(
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("arguments")] string? Arguments = null);

internal sealed record OpenAiModelsResponse(
    [property: JsonPropertyName("data")] List<OpenAiModelItem>? Data);

internal sealed record OpenAiModelItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("display_name")] string? DisplayName = null,
    [property: JsonPropertyName("group")] string? Group = null,
    [property: JsonPropertyName("owned_by")] string? OwnedBy = null,
    [property: JsonPropertyName("is_default")] bool? IsDefault = null,
    [property: JsonPropertyName("revision")] string? Revision = null,
    [property: JsonPropertyName("version")] string? Version = null,
    [property: JsonPropertyName("context_window")] int? ContextWindow = null,
    [property: JsonPropertyName("max_context_tokens")] int? MaxContextTokens = null,
    [property: JsonPropertyName("max_output_tokens")] int? MaxOutputTokens = null,
    [property: JsonPropertyName("capabilities")] OpenAiModelCapabilities? Capabilities = null);

internal sealed record OpenAiModelCapabilities(
    [property: JsonPropertyName("chat")] bool? Chat = null,
    [property: JsonPropertyName("stream")] bool? Stream = null,
    [property: JsonPropertyName("tool_calls")] bool? ToolCalls = null,
    [property: JsonPropertyName("embeddings")] bool? Embeddings = null,
    [property: JsonPropertyName("rerank")] bool? Rerank = null);
