using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AgentKit.Evaluator.Reporting;

public sealed record GitMetadata(
    string Commit,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? Branch = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] bool? Dirty = null);

public sealed record TokenUsageReport(
    int InputTokens,
    int OutputTokens,
    int TotalTokens,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] int? CacheReadTokens = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] int? CacheCreationTokens = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] int? ReasoningTokens = null)
{
    public static TokenUsageReport From(AgentTokenUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        return new TokenUsageReport(
            usage.InputTokens,
            usage.OutputTokens,
            usage.TotalTokens,
            usage.CacheReadTokens,
            usage.CacheCreationTokens,
            usage.ReasoningTokens);
    }

    public static TokenUsageReport? Combine(IEnumerable<TokenUsageReport?> usages)
    {
        ArgumentNullException.ThrowIfNull(usages);
        var hasAny = false;
        var input = 0;
        var output = 0;
        int? cacheRead = null;
        int? cacheCreation = null;
        int? reasoning = null;

        foreach (var usage in usages)
        {
            if (usage is null) continue;
            hasAny = true;
            input += usage.InputTokens;
            output += usage.OutputTokens;
            cacheRead = AddNullable(cacheRead, usage.CacheReadTokens);
            cacheCreation = AddNullable(cacheCreation, usage.CacheCreationTokens);
            reasoning = AddNullable(reasoning, usage.ReasoningTokens);
        }

        return hasAny
            ? new TokenUsageReport(input, output, input + output, cacheRead, cacheCreation, reasoning)
            : null;
    }

    private static int? AddNullable(int? left, int? right) =>
        left is null && right is null ? null : (left ?? 0) + (right ?? 0);
}

public sealed record AssertionReport(
    string Id,
    string Dimension,
    bool Matched,
    double Earned = 0,
    double Maximum = 0,
    bool Required = true,
    bool HardFail = false,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? Detail = null);

public sealed record ToolTraceReport(
    string Name,
    JToken Parameters,
    JToken Result,
    int Iteration,
    double ElapsedSeconds,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? CallId = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? Outcome = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? Error = null);

public sealed record StepReport(
    int StepIndex,
    string Input,
    IReadOnlyList<ToolTraceReport> Tools,
    JToken State,
    string Response,
    int IterationCount,
    double ElapsedSeconds,
    bool Valid,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? SubjectId = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? ContextId = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? Error = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] IReadOnlyList<string>? Thinking = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] TokenUsageReport? Usage = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record ScenarioReport(
    string Id,
    bool Valid,
    bool Passed,
    double Score,
    double ElapsedSeconds,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? FailureKind,
    IReadOnlyList<AssertionReport> Assertions,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? Name = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? Error = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] IReadOnlyList<StepReport>? Steps = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] TokenUsageReport? Usage = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record DimensionReport(
    string Dimension,
    double Score,
    double Weight,
    double Contribution);

public sealed record RepetitionReport(
    string SchemaVersion,
    string CandidateId,
    string Model,
    int Repetition,
    double Total,
    bool Incomplete,
    IReadOnlyList<DimensionReport> Dimensions,
    IReadOnlyList<ScenarioReport> Scenarios,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] DateTimeOffset? StartedAt = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? ScenarioHash = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] GitMetadata? Git = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? StrategyId = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? PromptHash = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] IReadOnlyList<string>? EnabledTools = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] TokenUsageReport? Usage = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record DimensionSummary(
    string Dimension,
    double MeanScore,
    double MeanContribution);

public sealed record CandidateSummary(
    string Id,
    string Model,
    int Repetitions,
    double Mean,
    double Minimum,
    double Maximum,
    double StandardDeviation,
    double CompletionRate,
    int IncompleteRuns,
    int InvalidScenarios,
    IReadOnlyList<DimensionSummary> Dimensions,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? StrategyId = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? PromptHash = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] IReadOnlyList<string>? EnabledTools = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record SummaryReport(
    string SchemaVersion,
    DateTimeOffset StartedAt,
    double FailBelow,
    bool Passed,
    IReadOnlyList<CandidateSummary> Candidates,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? ScenarioHash = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] GitMetadata? Git = null,
    [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] IReadOnlyDictionary<string, string>? Metadata = null);
