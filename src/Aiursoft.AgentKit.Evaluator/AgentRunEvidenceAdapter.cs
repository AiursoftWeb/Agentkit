using Aiursoft.AgentKit.Messages;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AgentKit.Evaluator;

/// <summary>Application-provided identity and state for one evaluated AgentKit run.</summary>
public sealed record EvaluationStepIdentity(
    int StepIndex,
    string? SubjectId = null,
    string? ContextId = null);

/// <summary>
/// Options controlling how <see cref="AgentRunEvidenceAdapter"/> extracts evaluation evidence
/// from an <see cref="AgentRunResult"/>.
/// </summary>
/// <param name="TranscriptStartIndex">
/// Zero-based index in <see cref="AgentRunResult.Transcript"/> where the evaluated run begins
/// (for example, the length of <see cref="AgentRunRequest.InitialMessages"/> in multi-turn conversations).
/// </param>
/// <param name="IncludeRejected">
/// When <see langword="true"/> (default), <see cref="ToolOutcome.Rejected"/> traces are included in
/// <see cref="EvaluationStepEvidence.Tools"/>. Set to <see langword="false"/> for approval workflows
/// where rejected proposals must not count as executed tool calls.
/// </param>
public sealed record AgentRunEvidenceOptions(
    int TranscriptStartIndex = 0,
    bool IncludeRejected = true);

/// <summary>
/// Converts a provider-neutral AgentKit run into deterministic evaluation evidence.
/// Applications own state capture and fixture definitions; this adapter only preserves
/// agent-call correlation and terminal behavior.
/// </summary>
public static class AgentRunEvidenceAdapter
{
    public static EvaluationStepEvidence ToStepEvidence(
        EvaluationStepIdentity identity,
        AgentRunResult run,
        JToken state,
        TimeSpan elapsed,
        AgentRunEvidenceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(state);

        var effectiveOptions = options ?? new AgentRunEvidenceOptions();
        if (effectiveOptions.TranscriptStartIndex < 0 || effectiveOptions.TranscriptStartIndex > run.Transcript.Count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"TranscriptStartIndex ({effectiveOptions.TranscriptStartIndex}) must be between 0 and {run.Transcript.Count}.");
        }

        var proposedCalls = ExtractProposedCalls(run.Transcript, effectiveOptions.TranscriptStartIndex);
        var correlatedResults = CorrelateResults(proposedCalls, run.Results);
        var correlatedTraces = CorrelateTraces(correlatedResults, run.Traces);

        var traces = correlatedTraces
            .Where(item => effectiveOptions.IncludeRejected || item.Result.Outcome != ToolOutcome.Rejected)
            .Select(item => new EvaluationToolTrace(
                item.Trace.ToolName,
                item.Call.Arguments.DeepClone(),
                item.Result.Output?.DeepClone() ?? JValue.CreateNull(),
                item.Iteration,
                item.Trace.Duration,
                item.Trace.CallId,
                item.Result.Outcome,
                item.Trace.Error ?? item.Result.Error))
            .ToArray();

        var thinking = ExtractThinkingBlocks(run.Transcript, effectiveOptions.TranscriptStartIndex);
        var valid = run.Outcome == AgentRunOutcome.Completed;
        return new EvaluationStepEvidence(
            identity.StepIndex,
            identity.SubjectId,
            identity.ContextId,
            traces,
            state.DeepClone(),
            run.FinalText,
            run.Iterations,
            elapsed,
            valid,
            valid ? null : FormatFailureError(run),
            thinking.Count > 0 ? thinking : null,
            run.TotalUsage,
            run.Outcome,
            run.Failure?.ModelFailureKind);
    }

    /// <summary>
    /// Extracts non-empty plaintext <see cref="ThinkingBlock"/> text entries from assistant turns
    /// starting at <paramref name="startIndex"/> in <paramref name="transcript"/>.
    /// </summary>
    public static IReadOnlyList<string> ExtractThinkingBlocks(
        IReadOnlyList<TranscriptMessage> transcript,
        int startIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        if (startIndex < 0 || startIndex > transcript.Count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(startIndex),
                $"Start index ({startIndex}) must be between 0 and {transcript.Count}.");
        }

        var blocks = new List<string>();
        for (var messageIndex = startIndex; messageIndex < transcript.Count; messageIndex++)
        {
            var message = transcript[messageIndex];
            if (message.Role != TranscriptRole.Assistant) continue;
            foreach (var thinking in message.Content.OfType<ThinkingBlock>())
            {
                if (!string.IsNullOrWhiteSpace(thinking.Text))
                {
                    blocks.Add(thinking.Text);
                }
            }
        }

        return blocks.ToArray();
    }

    public static string FormatFailureError(AgentRunResult run)
    {
        ArgumentNullException.ThrowIfNull(run);

        if (run.Failure is not { } failure)
            return $"Agent run ended with outcome '{run.Outcome}'.";

        var detail = failure.ModelFailureKind is { } kind && !string.IsNullOrWhiteSpace(failure.ExceptionType)
            ? $"{kind}, {failure.ExceptionType}: {failure.Message}"
            : failure.ModelFailureKind is { } failureKind
                ? $"{failureKind}: {failure.Message}"
                : !string.IsNullOrWhiteSpace(failure.ExceptionType)
                    ? $"{failure.ExceptionType}: {failure.Message}"
                    : failure.Message;

        return $"Agent run ended with outcome '{run.Outcome}' ({detail}).";
    }

    public static EvaluationEvidence ToEvidence(
        IReadOnlyList<EvaluationStepEvidence> steps,
        bool valid = true,
        string? error = null)
    {
        ArgumentNullException.ThrowIfNull(steps);
        return new EvaluationEvidence(steps.ToArray(), valid, error);
    }

    private static List<ProposedCall> ExtractProposedCalls(
        IReadOnlyList<TranscriptMessage> transcript,
        int startIndex)
    {
        var proposed = new List<ProposedCall>();
        var iteration = 0;

        for (var messageIndex = startIndex; messageIndex < transcript.Count; messageIndex++)
        {
            var message = transcript[messageIndex];
            if (message.Role != TranscriptRole.Assistant) continue;
            iteration++;

            var turnCalls = message.ToolCalls;
            if (turnCalls.Count == 0) continue;

            var seenInTurn = new HashSet<string>(StringComparer.Ordinal);
            foreach (var call in turnCalls)
            {
                if (!seenInTurn.Add(call.Id))
                    throw new ArgumentException("The run transcript contains duplicate tool call identifiers within a single assistant turn.", nameof(transcript));

                proposed.Add(new ProposedCall(iteration, call));
            }
        }

        return proposed;
    }

    private static List<CorrelatedResult> CorrelateResults(
        IReadOnlyList<ProposedCall> proposedCalls,
        IReadOnlyList<ToolResult> results)
    {
        var correlated = new List<CorrelatedResult>(results.Count);
        var callCursor = 0;

        foreach (var result in results)
        {
            var matched = false;
            while (callCursor < proposedCalls.Count)
            {
                var candidate = proposedCalls[callCursor++];
                if (string.Equals(candidate.Call.Id, result.CallId, StringComparison.Ordinal) &&
                    string.Equals(candidate.Call.Name, result.Name, StringComparison.Ordinal))
                {
                    correlated.Add(new CorrelatedResult(candidate.Iteration, candidate.Call, result));
                    matched = true;
                    break;
                }
            }

            if (!matched)
                throw new ArgumentException("A tool result cannot be correlated to its tool call.", nameof(results));
        }

        return correlated;
    }

    private static List<CorrelatedTrace> CorrelateTraces(
        IReadOnlyList<CorrelatedResult> correlatedResults,
        IReadOnlyList<ToolTrace> traces)
    {
        var correlated = new List<CorrelatedTrace>(traces.Count);
        var resultCursor = 0;

        foreach (var trace in traces)
        {
            var matched = false;
            while (resultCursor < correlatedResults.Count)
            {
                var candidate = correlatedResults[resultCursor++];
                if (string.Equals(candidate.Call.Id, trace.CallId, StringComparison.Ordinal) &&
                    string.Equals(candidate.Call.Name, trace.ToolName, StringComparison.Ordinal) &&
                    candidate.Result.Outcome == trace.Outcome)
                {
                    correlated.Add(new CorrelatedTrace(candidate.Iteration, candidate.Call, candidate.Result, trace));
                    matched = true;
                    break;
                }
            }

            if (!matched)
                throw new ArgumentException("A tool trace cannot be correlated to a matching tool call and result.", nameof(traces));
        }

        return correlated;
    }

    private readonly record struct ProposedCall(int Iteration, ToolCall Call);
    private readonly record struct CorrelatedResult(int Iteration, ToolCall Call, ToolResult Result);
    private readonly record struct CorrelatedTrace(int Iteration, ToolCall Call, ToolResult Result, ToolTrace Trace);
}
