using System.Text.Json.Serialization;
using SonnetDB.Analysis;

namespace SonnetDB.Analysis;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(AnalysisJobRecord))]
[JsonSerializable(typeof(AnalysisJobAttemptRecord))]
[JsonSerializable(typeof(AnalysisModelRunRecord))]
[JsonSerializable(typeof(AnalysisResultRecord))]
[JsonSerializable(typeof(AnalysisEvidenceReference))]
[JsonSerializable(typeof(AnalysisClaim))]
[JsonSerializable(typeof(AnalysisFeedbackRecord))]
[JsonSerializable(typeof(AnalysisFailure))]
[JsonSerializable(typeof(List<AnalysisEvidenceReference>))]
[JsonSerializable(typeof(List<AnalysisClaim>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class AnalysisJobJsonContext : JsonSerializerContext;
