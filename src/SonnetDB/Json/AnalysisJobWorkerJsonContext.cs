using System.Text.Json.Serialization;
using SonnetDB;

namespace SonnetDB.Json;

/// <summary>分析任务队列消息的 source-generated JSON 元数据。</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = false)]
[JsonSerializable(typeof(AnalysisJobQueueEnvelope))]
internal partial class AnalysisJobWorkerJsonContext : JsonSerializerContext
{
}
