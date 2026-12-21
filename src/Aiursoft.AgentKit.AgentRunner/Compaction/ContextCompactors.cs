using System.Text;
using Aiursoft.AgentKit.Messages;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AgentKit.AgentRunner.Compaction;

internal static class TranscriptTurnPartitioner
{
    public static (IReadOnlyList<TranscriptMessage> LeadingSystem, IReadOnlyList<IReadOnlyList<TranscriptMessage>> TurnGroups) Partition(
        IReadOnlyList<TranscriptMessage> transcript)
    {
        var leadingSystem = new List<TranscriptMessage>();
        var index = 0;
        while (index < transcript.Count && transcript[index].Role == TranscriptRole.System)
        {
            leadingSystem.Add(transcript[index]);
            index++;
        }

        var groups = new List<IReadOnlyList<TranscriptMessage>>();
        List<TranscriptMessage>? current = null;
        var openCalls = new HashSet<string>(StringComparer.Ordinal);

        for (; index < transcript.Count; index++)
        {
            var message = transcript[index];
            var startsNewGroup = current is null || (message.Role == TranscriptRole.User && openCalls.Count == 0);
            if (startsNewGroup)
            {
                current = [];
                groups.Add(current);
            }

            current!.Add(message);

            if (message.Role == TranscriptRole.Assistant)
            {
                foreach (var call in message.ToolCalls)
                    openCalls.Add(call.Id);
            }
            else if (message.Role == TranscriptRole.Tool)
            {
                foreach (var result in message.ToolResults)
                    openCalls.Remove(result.CallId);
            }
        }

        return (leadingSystem, groups);
    }

    public static int EstimateCharacters(IReadOnlyList<TranscriptMessage> transcript)
    {
        var total = 0;
        foreach (var message in transcript)
        {
            foreach (var block in message.Content)
            {
                total += block switch
                {
                    TextBlock text => text.Text.Length,
                    ThinkingBlock thinking => (thinking.Text?.Length ?? 0) + (thinking.RedactedData?.Length ?? 0),
                    ToolCallBlock call => call.Call.Name.Length + call.Call.Arguments.ToString(Formatting.None).Length,
                    ToolResultBlock result => result.Result.Name.Length +
                        (result.Result.Output?.ToString(Formatting.None).Length ?? 0) +
                        (result.Result.Error?.Length ?? 0),
                    _ => 0
                };
            }
        }

        return total;
    }

    public static bool ShouldCompact(
        ContextCompactionContext context,
        int? triggerInputTokens,
        int? triggerCharacters)
    {
        if (context.IsRecoveryAfterLengthLimit)
            return true;
        if (triggerInputTokens is null && triggerCharacters is null)
            return true;
        if (triggerInputTokens is { } tokenLimit && context.LastInputTokens is { } lastInput && lastInput >= tokenLimit)
            return true;
        if (triggerCharacters is { } charLimit && EstimateCharacters(context.Transcript) >= charLimit)
            return true;
        return false;
    }

    public static string RenderForSummary(IReadOnlyList<IReadOnlyList<TranscriptMessage>> groups, int maxEntryChars = 2_000)
    {
        var builder = new StringBuilder();
        foreach (var group in groups)
        {
            foreach (var message in group)
            {
                builder.Append('[').Append(message.Role).AppendLine("]");
                foreach (var block in message.Content)
                {
                    switch (block)
                    {
                        case TextBlock text when !string.IsNullOrWhiteSpace(text.Text):
                            builder.AppendLine(Truncate(text.Text, maxEntryChars));
                            break;
                        case ToolCallBlock call:
                            builder.Append("ToolCall ").Append(call.Call.Name).Append('(')
                                .Append(Truncate(call.Call.Arguments.ToString(Formatting.None), maxEntryChars))
                                .AppendLine(")");
                            break;
                        case ToolResultBlock result:
                            var payload = result.Result.Output?.ToString(Formatting.None) ?? result.Result.Error ?? string.Empty;
                            builder.Append("ToolResult ").Append(result.Result.Name).Append(" [").Append(result.Result.Outcome).Append("]: ")
                                .AppendLine(Truncate(payload, maxEntryChars));
                            break;
                    }
                }
            }
        }

        return builder.ToString().Trim();
    }

    private static string Truncate(string value, int maxChars) =>
        value.Length <= maxChars ? value : $"{value[..maxChars]}... [truncated {value.Length - maxChars} chars]";
}

/// <summary>
/// L1 deterministic zero-model-cost compactor. Strips historical <see cref="ThinkingBlock"/>
/// entries from completed prior user turns and replaces oversized older tool outputs with
/// compact placeholders while preserving every <see cref="ToolCall"/> / <see cref="ToolResult"/>
/// pair and tool-call structure.
/// </summary>
public sealed class MicroContextCompactor : IContextCompactor
{
    private readonly int keepRecentToolMessages;
    private readonly int maxToolOutputChars;
    private readonly bool stripHistoricalThinking;
    private readonly int? triggerInputTokens;
    private readonly int? triggerCharacters;

    public MicroContextCompactor(
        int keepRecentToolMessages = 2,
        int maxToolOutputChars = 4_000,
        bool stripHistoricalThinking = true,
        int? triggerInputTokens = null,
        int? triggerCharacters = null)
    {
        if (keepRecentToolMessages < 0)
            throw new ArgumentOutOfRangeException(nameof(keepRecentToolMessages), "keepRecentToolMessages cannot be negative.");
        if (maxToolOutputChars <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxToolOutputChars), "maxToolOutputChars must be positive.");
        if (triggerInputTokens is <= 0)
            throw new ArgumentOutOfRangeException(nameof(triggerInputTokens), "triggerInputTokens must be positive when specified.");
        if (triggerCharacters is <= 0)
            throw new ArgumentOutOfRangeException(nameof(triggerCharacters), "triggerCharacters must be positive when specified.");

        this.keepRecentToolMessages = keepRecentToolMessages;
        this.maxToolOutputChars = maxToolOutputChars;
        this.stripHistoricalThinking = stripHistoricalThinking;
        this.triggerInputTokens = triggerInputTokens;
        this.triggerCharacters = triggerCharacters;
    }

    public ValueTask<ContextCompactionResult?> CompactAsync(
        ContextCompactionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!TranscriptTurnPartitioner.ShouldCompact(context, triggerInputTokens, triggerCharacters))
            return ValueTask.FromResult<ContextCompactionResult?>(null);

        var transcript = context.Transcript;
        var lastUserIndex = -1;
        for (var i = transcript.Count - 1; i >= 0; i--)
        {
            if (transcript[i].Role == TranscriptRole.User)
            {
                lastUserIndex = i;
                break;
            }
        }

        var toolMessageIndices = new List<int>();
        for (var i = 0; i < transcript.Count; i++)
        {
            if (transcript[i].Role == TranscriptRole.Tool)
                toolMessageIndices.Add(i);
        }

        var protectedToolIndices = new HashSet<int>(
            toolMessageIndices.Skip(Math.Max(0, toolMessageIndices.Count - keepRecentToolMessages)));

        var changed = false;
        var strippedThinkingCount = 0;
        var compactedToolOutputCount = 0;
        var updated = new List<TranscriptMessage>(transcript.Count);

        for (var i = 0; i < transcript.Count; i++)
        {
            var message = transcript[i];

            if (stripHistoricalThinking &&
                message.Role == TranscriptRole.Assistant &&
                lastUserIndex > 0 &&
                i < lastUserIndex &&
                message.Content.OfType<ThinkingBlock>().Any())
            {
                var remaining = message.Content
                    .Where(block => block is not ThinkingBlock)
                    .Select(ContentBlockCloner.DeepCopy)
                    .ToArray();
                if (remaining.Length > 0)
                {
                    strippedThinkingCount += message.Content.Count - remaining.Length;
                    updated.Add(new TranscriptMessage(message.Role, remaining, message.IsMeta));
                    changed = true;
                    continue;
                }
            }

            if (message.Role == TranscriptRole.Tool && !protectedToolIndices.Contains(i))
            {
                var newBlocks = new List<AgentContentBlock>(message.Content.Count);
                var messageChanged = false;
                foreach (var block in message.Content)
                {
                    if (block is ToolResultBlock resultBlock && resultBlock.Result.Output is { } output)
                    {
                        var serialized = output.ToString(Formatting.None);
                        if (serialized.Length > maxToolOutputChars)
                        {
                            var placeholder = new JValue($"[compacted: {resultBlock.Result.Name} output omitted ({serialized.Length} chars)]");
                            newBlocks.Add(new ToolResultBlock(resultBlock.Result with { Output = placeholder }));
                            compactedToolOutputCount++;
                            messageChanged = true;
                            continue;
                        }
                    }

                    newBlocks.Add(ContentBlockCloner.DeepCopy(block));
                }

                if (messageChanged)
                {
                    updated.Add(new TranscriptMessage(message.Role, newBlocks, message.IsMeta));
                    changed = true;
                    continue;
                }
            }

            updated.Add(message.DeepCopy());
        }

        if (!changed)
            return ValueTask.FromResult<ContextCompactionResult?>(null);

        var summary = $"Micro-compacted transcript (strippedThinking={strippedThinkingCount}, compactedToolOutputs={compactedToolOutputCount}).";
        return ValueTask.FromResult<ContextCompactionResult?>(new ContextCompactionResult(updated, summary));
    }
}

/// <summary>
/// L2 deterministic turn-group sliding-window compactor. Preserves leading system messages
/// and the most recent complete turn groups without ever splitting tool-call/result pairs.
/// </summary>
public sealed class SlidingWindowContextCompactor : IContextCompactor
{
    private readonly int keepRecentTurnGroups;
    private readonly int? triggerInputTokens;
    private readonly int? triggerCharacters;

    public SlidingWindowContextCompactor(
        int keepRecentTurnGroups = 4,
        int? triggerInputTokens = null,
        int? triggerCharacters = null)
    {
        if (keepRecentTurnGroups <= 0)
            throw new ArgumentOutOfRangeException(nameof(keepRecentTurnGroups), "keepRecentTurnGroups must be positive.");
        if (triggerInputTokens is <= 0)
            throw new ArgumentOutOfRangeException(nameof(triggerInputTokens), "triggerInputTokens must be positive when specified.");
        if (triggerCharacters is <= 0)
            throw new ArgumentOutOfRangeException(nameof(triggerCharacters), "triggerCharacters must be positive when specified.");

        this.keepRecentTurnGroups = keepRecentTurnGroups;
        this.triggerInputTokens = triggerInputTokens;
        this.triggerCharacters = triggerCharacters;
    }

    public ValueTask<ContextCompactionResult?> CompactAsync(
        ContextCompactionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!TranscriptTurnPartitioner.ShouldCompact(context, triggerInputTokens, triggerCharacters))
            return ValueTask.FromResult<ContextCompactionResult?>(null);

        var (leadingSystem, groups) = TranscriptTurnPartitioner.Partition(context.Transcript);
        if (groups.Count <= keepRecentTurnGroups)
            return ValueTask.FromResult<ContextCompactionResult?>(null);

        var droppedCount = groups.Count - keepRecentTurnGroups;
        var compacted = new List<TranscriptMessage>(leadingSystem.Count + context.Transcript.Count);
        compacted.AddRange(leadingSystem.Select(message => message.DeepCopy()));
        foreach (var group in groups.Skip(droppedCount))
        {
            compacted.AddRange(group.Select(message => message.DeepCopy()));
        }

        var summary = $"Pruned {droppedCount} older turn group(s); retained {keepRecentTurnGroups} recent turn group(s).";
        return ValueTask.FromResult<ContextCompactionResult?>(new ContextCompactionResult(compacted, summary));
    }
}

/// <summary>
/// L3 model-assisted summarization compactor. Retains leading system messages and the most
/// recent complete turn groups, and summarizes dropped older turn groups using a caller-supplied
/// <see cref="IAgentModelClient"/> into a metadata anchor message.
/// </summary>
public sealed class SummarizingContextCompactor : IContextCompactor
{
    public const string DefaultSummarizationPrompt =
        "Summarize the earlier conversation turns concisely and factually for continuation. " +
        "Preserve user goals, confirmed decisions, key file paths/identifiers, constraints, and unresolved tasks. " +
        "Do not invent facts or call any tools.";

    private readonly IAgentModelClient summarizerModel;
    private readonly int keepRecentTurnGroups;
    private readonly int? triggerInputTokens;
    private readonly int? triggerCharacters;
    private readonly string summarizationPrompt;
    private readonly string summaryPrefix;

    public SummarizingContextCompactor(
        IAgentModelClient summarizerModel,
        int keepRecentTurnGroups = 3,
        int? triggerInputTokens = null,
        int? triggerCharacters = null,
        string? summarizationPrompt = null,
        string summaryPrefix = "[Compacted Conversation Summary]")
    {
        this.summarizerModel = summarizerModel ?? throw new ArgumentNullException(nameof(summarizerModel));
        if (keepRecentTurnGroups <= 0)
            throw new ArgumentOutOfRangeException(nameof(keepRecentTurnGroups), "keepRecentTurnGroups must be positive.");
        if (triggerInputTokens is <= 0)
            throw new ArgumentOutOfRangeException(nameof(triggerInputTokens), "triggerInputTokens must be positive when specified.");
        if (triggerCharacters is <= 0)
            throw new ArgumentOutOfRangeException(nameof(triggerCharacters), "triggerCharacters must be positive when specified.");
        if (string.IsNullOrWhiteSpace(summaryPrefix))
            throw new ArgumentException("summaryPrefix is required.", nameof(summaryPrefix));

        this.keepRecentTurnGroups = keepRecentTurnGroups;
        this.triggerInputTokens = triggerInputTokens;
        this.triggerCharacters = triggerCharacters;
        this.summarizationPrompt = string.IsNullOrWhiteSpace(summarizationPrompt)
            ? DefaultSummarizationPrompt
            : summarizationPrompt;
        this.summaryPrefix = summaryPrefix;
    }

    public async ValueTask<ContextCompactionResult?> CompactAsync(
        ContextCompactionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!TranscriptTurnPartitioner.ShouldCompact(context, triggerInputTokens, triggerCharacters))
            return null;

        var (leadingSystem, groups) = TranscriptTurnPartitioner.Partition(context.Transcript);
        if (groups.Count <= keepRecentTurnGroups)
            return null;

        var droppedCount = groups.Count - keepRecentTurnGroups;
        var droppedGroups = groups.Take(droppedCount).ToArray();
        var rendered = TranscriptTurnPartitioner.RenderForSummary(droppedGroups);
        if (string.IsNullOrWhiteSpace(rendered))
            return null;

        var summaryResponse = await summarizerModel.CompleteAsync(
            new AgentModelRequest(
                [
                    TranscriptMessage.System(summarizationPrompt),
                    TranscriptMessage.User(rendered)
                ],
                [],
                new AgentThinkingOptions(ThinkingMode.Disabled)),
            cancellationToken);

        var summaryText = summaryResponse.Text.Trim();
        if (string.IsNullOrWhiteSpace(summaryText))
            return null;

        var compacted = new List<TranscriptMessage>();
        compacted.AddRange(leadingSystem.Select(message => message.DeepCopy()));
        compacted.Add(new TranscriptMessage(
            TranscriptRole.Assistant,
            [new TextBlock($"{summaryPrefix}\n{summaryText}")],
            IsMeta: true));
        foreach (var group in groups.Skip(droppedCount))
        {
            compacted.AddRange(group.Select(message => message.DeepCopy()));
        }

        return new ContextCompactionResult(compacted, summaryText);
    }
}

/// <summary>
/// Composes multiple <see cref="IContextCompactor"/> stages in order (for example L1 micro-compaction,
/// followed by L2 sliding-window or L3 summarization). Each stage receives the updated transcript
/// from earlier stages.
/// </summary>
public sealed class CompositeContextCompactor : IContextCompactor
{
    private readonly IReadOnlyList<IContextCompactor> stages;

    public CompositeContextCompactor(params IContextCompactor[] stages)
        : this((IEnumerable<IContextCompactor>)stages)
    {
    }

    public CompositeContextCompactor(IEnumerable<IContextCompactor> stages)
    {
        ArgumentNullException.ThrowIfNull(stages);
        var list = stages.Cast<IContextCompactor?>().ToArray();
        if (list.Any(stage => stage is null))
            throw new ArgumentException("Compaction stages cannot contain null entries.", nameof(stages));
        this.stages = list.Select(stage => stage!).ToArray();
    }

    public async ValueTask<ContextCompactionResult?> CompactAsync(
        ContextCompactionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var current = context;
        var summaries = new List<string>();
        var anyApplied = false;

        foreach (var stage in stages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stageResult = await stage.CompactAsync(current, cancellationToken);
            if (stageResult is null) continue;

            anyApplied = true;
            if (!string.IsNullOrWhiteSpace(stageResult.Summary))
                summaries.Add(stageResult.Summary);
            current = current with { Transcript = stageResult.Transcript };
        }

        return anyApplied
            ? new ContextCompactionResult(current.Transcript, summaries.Count == 0 ? null : string.Join(" | ", summaries))
            : null;
    }
}
