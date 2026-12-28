using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace Aiursoft.AgentKit.Evaluator.Reporting;

/// <summary>Domain-provided display context for one evaluated step when building a report.</summary>
public sealed record ExamStepContext(
    string Input = "",
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Builds structured repetition and summary evaluation reports from domain-neutral
/// <see cref="EvaluationCaseResult"/> and <see cref="EvaluationScore"/> records.
/// </summary>
public static class ExamReportBuilder
{
    public const string DefaultSchemaVersion = "1.0";

    public static string? ClassifyFailureKind(EvaluationCaseResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Valid) return null;

        var failedStep = result.Steps?.FirstOrDefault(step => !step.Valid && step.Outcome.HasValue)
            ?? result.Steps?.FirstOrDefault(step => step.Outcome is { } outcome && outcome != AgentRunOutcome.Completed);
        if (failedStep?.Outcome is { } stepOutcome)
        {
            return MapOutcomeToFailureKind(stepOutcome);
        }

        var error = result.Error;
        if (string.IsNullOrWhiteSpace(error)) return "InvalidEvidence";
        if (string.Equals(error, "ExecutionFailure", StringComparison.Ordinal)) return "ExecutionFailure";
        if (error.Contains("Timeout", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("Cancel", StringComparison.OrdinalIgnoreCase))
            return "Timeout";
        if (error.Contains("outcome 'MaxIterations'", StringComparison.Ordinal)) return "MaxIterations";
        if (error.Contains("outcome 'ModelFailure'", StringComparison.Ordinal)) return "ModelFailure";
        if (error.Contains("outcome 'Length'", StringComparison.Ordinal)) return "LengthLimit";
        if (error.Contains("outcome 'Refused'", StringComparison.Ordinal)) return "Refused";
        if (error.Contains("outcome 'InvalidConfiguration'", StringComparison.Ordinal)) return "InvalidConfiguration";
        if (error.Contains("outcome 'ApprovalFailure'", StringComparison.Ordinal)) return "ApprovalFailure";
        if (error.Contains("outcome 'ApprovalDeferred'", StringComparison.Ordinal)) return "ApprovalDeferred";
        return "InvalidEvidence";
    }

    public static ScenarioReport BuildScenarioReport(
        EvaluationCaseResult result,
        TimeSpan elapsed,
        bool includeTrace = true,
        string? name = null,
        Func<int, ExamStepContext?>? stepContextProvider = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        var assertions = result.Assertions
            .Select(assertion => new AssertionReport(
                assertion.Id,
                assertion.Dimension,
                assertion.Matched,
                assertion.Earned,
                assertion.Maximum,
                assertion.Required,
                assertion.HardFail,
                includeTrace && !string.IsNullOrWhiteSpace(assertion.Detail) ? assertion.Detail : null))
            .ToArray();

        IReadOnlyList<StepReport>? steps = null;
        if (includeTrace && result.Steps is { Count: > 0 })
        {
            var stepReports = new List<StepReport>(result.Steps.Count);
            foreach (var step in result.Steps)
            {
                var context = stepContextProvider?.Invoke(step.StepIndex);
                var thinking = step.Thinking is { Count: > 0 } ? step.Thinking.ToArray() : null;
                var stepUsage = step.Usage is not null ? TokenUsageReport.From(step.Usage) : null;
                var stepMetadata = CopyMetadata(context?.Metadata);

                stepReports.Add(new StepReport(
                    step.StepIndex,
                    context?.Input ?? string.Empty,
                    step.Tools.Select(tool => new ToolTraceReport(
                        tool.Name,
                        tool.Parameters.DeepClone(),
                        tool.Result.DeepClone(),
                        tool.Iteration,
                        tool.Elapsed.TotalSeconds,
                        tool.CallId,
                        tool.Outcome?.ToString(),
                        string.IsNullOrWhiteSpace(tool.Error) ? null : tool.Error)).ToArray(),
                    step.State.DeepClone(),
                    step.Response,
                    step.IterationCount,
                    step.Elapsed.TotalSeconds,
                    step.Valid,
                    string.IsNullOrWhiteSpace(step.SubjectId) ? null : step.SubjectId,
                    string.IsNullOrWhiteSpace(step.ContextId) ? null : step.ContextId,
                    string.IsNullOrWhiteSpace(step.Error) ? null : step.Error,
                    thinking,
                    stepUsage,
                    stepMetadata));
            }

            steps = stepReports;
        }

        var scenarioUsage = result.Steps is { Count: > 0 }
            ? TokenUsageReport.Combine(result.Steps.Select(step => step.Usage is not null ? TokenUsageReport.From(step.Usage) : null))
            : null;

        return new ScenarioReport(
            result.CaseId,
            result.Valid,
            result.Passed,
            result.Score,
            elapsed.TotalSeconds,
            ClassifyFailureKind(result),
            assertions,
            string.IsNullOrWhiteSpace(name) ? null : name,
            includeTrace && !string.IsNullOrWhiteSpace(result.Error) ? result.Error : null,
            steps,
            scenarioUsage,
            CopyMetadata(metadata));
    }

    public static RepetitionReport BuildRepetitionReport(
        string candidateId,
        string model,
        int repetition,
        EvaluationScore score,
        IReadOnlyList<ScenarioReport> scenarios,
        DateTimeOffset? startedAt = null,
        string? scenarioHash = null,
        GitMetadata? git = null,
        string? strategyId = null,
        string? promptHash = null,
        IReadOnlyList<string>? enabledTools = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        string schemaVersion = DefaultSchemaVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(score);
        ArgumentNullException.ThrowIfNull(scenarios);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaVersion);
        if (repetition < 1)
            throw new ArgumentOutOfRangeException(nameof(repetition), "Repetition must be at least 1.");

        var dimensions = score.Dimensions
            .Select(d => new DimensionReport(d.Dimension, d.Score, d.Weight, d.Contribution))
            .ToArray();
        var usage = TokenUsageReport.Combine(scenarios.Select(s => s.Usage));

        return new RepetitionReport(
            schemaVersion,
            candidateId,
            model,
            repetition,
            score.Total,
            score.Incomplete,
            dimensions,
            scenarios.ToArray(),
            startedAt,
            string.IsNullOrWhiteSpace(scenarioHash) ? null : scenarioHash,
            git,
            string.IsNullOrWhiteSpace(strategyId) ? null : strategyId,
            string.IsNullOrWhiteSpace(promptHash) ? null : promptHash,
            enabledTools is { Count: > 0 } ? enabledTools.ToArray() : null,
            usage,
            CopyMetadata(metadata));
    }

    public static CandidateSummary SummarizeCandidate(
        string candidateId,
        string model,
        IReadOnlyList<RepetitionReport> runs,
        string? strategyId = null,
        string? promptHash = null,
        IReadOnlyList<string>? enabledTools = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0)
            throw new ArgumentException("At least one repetition run is required to summarize a candidate.", nameof(runs));

        var totals = runs.Select(run => run.Total).ToArray();
        var mean = totals.Average();
        var variance = Math.Max(0d, totals.Average(total => Math.Pow(total - mean, 2)));
        var dimensionNames = runs
            .SelectMany(run => run.Dimensions.Select(d => d.Dimension))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        var dimensions = dimensionNames
            .Select(name =>
            {
                var matching = runs
                    .Select(run => run.Dimensions.FirstOrDefault(d => string.Equals(d.Dimension, name, StringComparison.Ordinal)))
                    .Where(d => d is not null)
                    .Cast<DimensionReport>()
                    .ToArray();
                return new DimensionSummary(
                    name,
                    matching.Length == 0 ? 0 : matching.Average(d => d.Score),
                    matching.Length == 0 ? 0 : matching.Average(d => d.Contribution));
            })
            .ToArray();

        return new CandidateSummary(
            candidateId,
            model,
            runs.Count,
            mean,
            totals.Min(),
            totals.Max(),
            Math.Sqrt(variance),
            runs.Count(run => !run.Incomplete) / (double)runs.Count,
            runs.Count(run => run.Incomplete),
            runs.Sum(run => run.Scenarios.Count(scenario => !scenario.Valid)),
            dimensions,
            string.IsNullOrWhiteSpace(strategyId) ? null : strategyId,
            string.IsNullOrWhiteSpace(promptHash) ? null : promptHash,
            enabledTools is { Count: > 0 } ? enabledTools.ToArray() : null,
            CopyMetadata(metadata));
    }

    public static SummaryReport BuildSummaryReport(
        DateTimeOffset startedAt,
        double failBelow,
        IReadOnlyList<CandidateSummary> candidates,
        string? scenarioHash = null,
        GitMetadata? git = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        string schemaVersion = DefaultSchemaVersion)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaVersion);
        if (!double.IsFinite(failBelow) || failBelow is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(failBelow), "FailBelow must be a finite number between 0 and 100.");

        var candidateArray = candidates.ToArray();
        var passed = candidateArray.Length > 0 && candidateArray.All(summary =>
            summary.IncompleteRuns == 0 && summary.Mean >= failBelow);

        return new SummaryReport(
            schemaVersion,
            startedAt,
            failBelow,
            passed,
            candidateArray,
            string.IsNullOrWhiteSpace(scenarioHash) ? null : scenarioHash,
            git,
            CopyMetadata(metadata));
    }

    public static string ComputeSha256Hash(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return ComputeSha256Hash(JsonConvert.SerializeObject(value, Formatting.None));
    }

    public static string ComputeSha256Hash(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static string MapOutcomeToFailureKind(AgentRunOutcome outcome) => outcome switch
    {
        AgentRunOutcome.MaxIterations => "MaxIterations",
        AgentRunOutcome.ModelFailure => "ModelFailure",
        AgentRunOutcome.Length => "LengthLimit",
        AgentRunOutcome.Refused => "Refused",
        AgentRunOutcome.InvalidConfiguration => "InvalidConfiguration",
        AgentRunOutcome.Cancelled => "Timeout",
        AgentRunOutcome.ApprovalFailure => "ApprovalFailure",
        AgentRunOutcome.ApprovalDeferred => "ApprovalDeferred",
        _ => "InvalidEvidence"
    };

    private static IReadOnlyDictionary<string, string>? CopyMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0) return null;
        var copy = new Dictionary<string, string>(metadata.Count, StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                copy[key] = value;
            }
        }

        return copy.Count > 0 ? copy : null;
    }
}
