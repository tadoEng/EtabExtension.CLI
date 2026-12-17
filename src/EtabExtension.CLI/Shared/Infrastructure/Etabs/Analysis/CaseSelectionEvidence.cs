using System.Text.Json.Serialization;

namespace EtabExtension.CLI.Shared.Infrastructure.Etabs.Analysis;

public sealed record UnfinishedAnalysisCase(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("status")] object Status);

/// <summary>Saved census and submitted outcomes for an Analyze Version model-flags request.</summary>
public sealed record CaseSelectionEvidence
{
    public const string ModelFlags = "modelFlags";
    public const string RefusedBeforeDispatch = "refusedBeforeDispatch";
    public const string OutcomeUnknown = "outcomeUnknown";
    public const string SelectedCaseUnfinished = "selectedCaseUnfinished";
    public const string PostRunCheckFailed = "postRunCheckFailed";

    [JsonPropertyName("mode")] public string Mode { get; init; } = ModelFlags;
    [JsonPropertyName("submitted"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool? Submitted { get; init; } = false;
    [JsonPropertyName("casesRun")] public IReadOnlyList<string> CasesRun { get; init; } = [];
    [JsonPropertyName("casesDoNotRun"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public IReadOnlyList<string>? CasesDoNotRun { get; init; }
    [JsonPropertyName("casesFinished"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public IReadOnlyList<string>? CasesFinished { get; init; }
    [JsonPropertyName("casesNotFinished"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public IReadOnlyList<UnfinishedAnalysisCase>? CasesNotFinished { get; init; }
    [JsonPropertyName("caseCount"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? CaseCount { get; init; }
    [JsonPropertyName("runCount")] public int RunCount => CasesRun.Count;
    [JsonPropertyName("doNotRunCount"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? DoNotRunCount => CasesDoNotRun?.Count;
    [JsonPropertyName("finishedCount"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? FinishedCount => CasesFinished?.Count;
    [JsonPropertyName("notFinishedCount"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? NotFinishedCount => CasesNotFinished?.Count;
    [JsonPropertyName("failureKind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FailureKind { get; init; }

    internal static CaseSelectionEvidence Refused => new()
    {
        FailureKind = RefusedBeforeDispatch,
        CasesFinished = [],
        CasesNotFinished = []
    };
}

internal sealed record ModelFlagCensus(IReadOnlyList<string> Selected, IReadOnlyList<string> Excluded)
{
    internal int Count => Selected.Count + Excluded.Count;

    internal CaseSelectionEvidence Refused() => CaseSelectionEvidence.Refused with
    {
        CaseCount = Count,
        CasesRun = Selected,
        CasesDoNotRun = Excluded
    };

    internal CaseSelectionEvidence Submitted() => new()
    {
        CaseCount = Count,
        CasesRun = Selected,
        CasesDoNotRun = Excluded,
        Submitted = true,
        FailureKind = CaseSelectionEvidence.OutcomeUnknown
    };
}
