using Aiursoft.AgentKit.Messages;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AgentKit;

public enum AgentFinishReason
{
    Stop,
    ToolCalls,
    Length,
    Refusal
}

public enum ApprovalDecision
{
    Execute,
    Defer,
    Reject
}

public enum ApprovalBatchMode
{
    /// <summary>
    /// If any tool call in a model batch is deferred, no tools in that batch execute and
    /// the run pauses with the deferred calls in <see cref="AgentRunResult.PendingCalls"/>.
    /// </summary>
    Atomic,

    /// <summary>
    /// Non-deferred tool calls in a model batch execute and their results are captured in
    /// an immutable <see cref="AgentRunCheckpoint"/> while deferred calls await resolution.
    /// </summary>
    Checkpointed
}

public enum AgentRunOutcome
{
    Completed,
    ApprovalDeferred,
    MaxIterations,
    Cancelled,
    ModelFailure,
    ApprovalFailure,
    InvalidConfiguration,
    Length,
    Refused
}

public enum ModelFailureKind
{
    ClientException,
    InconsistentResponse
}

public enum AgentRunEventKind
{
    AssistantContent,
    ToolCallProposed,
    ToolExecutionStarted,
    ToolExecutionCompleted,
    RunCompleted
}

/// <summary>
/// A provider-neutral progress event for host observability and diagnostics.
/// </summary>
public sealed record AgentRunEvent(
    long Sequence,
    int Iteration,
    AgentRunEventKind Kind,
    string? Text = null,
    ToolCall? ToolCall = null,
    string? ToolName = null,
    ToolOutcome? ToolOutcome = null,
    AgentRunOutcome? RunOutcome = null,
    bool? HasToolCalls = null,
    string? ToolCallId = null,
    string? Error = null,
    ModelFailureKind? FailureKind = null,
    string? FailureExceptionType = null)
{
    public AgentRunEvent DeepCopy() => this with
    {
        ToolCall = ToolCall?.DeepCopy()
    };
}

public sealed record ToolDefinition
{
    public string Name { get; }
    public string Description { get; }
    public JToken InputSchema { get; }
    public bool RequiresApproval { get; }

    public ToolDefinition(string name, string description, JToken inputSchema, bool requiresApproval = false)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Tool name is required.", nameof(name));
        if (string.IsNullOrWhiteSpace(description)) throw new ArgumentException("Tool description is required.", nameof(description));

        Name = name;
        Description = description;
        ArgumentNullException.ThrowIfNull(inputSchema);
        InputSchema = inputSchema.DeepClone();
        RequiresApproval = requiresApproval;
    }

    public ToolDefinition(string name, string description, bool requiresApproval = false)
        : this(name, description, new JObject(), requiresApproval)
    {
    }
}

public sealed record AgentToolExecutionContext(string ToolCallId, string ToolName, int Iteration);

public interface IAgentToolExecutionObserver
{
    void SetExecutionContext(AgentToolExecutionContext context);
}

public interface IAgentTool
{
    ToolDefinition Definition { get; }

    ValueTask<JToken> ExecuteAsync(JToken arguments, CancellationToken cancellationToken);
}

public interface IAgentModelClient
{
    ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken);
}

public sealed record AgentModelRequest
{
    public IReadOnlyList<TranscriptMessage> Transcript { get; }
    public IReadOnlyList<ToolDefinition> Tools { get; }

    public AgentModelRequest(IEnumerable<TranscriptMessage> transcript, IEnumerable<ToolDefinition> tools)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(tools);
        var messages = transcript.Cast<TranscriptMessage?>().ToArray();
        var descriptors = tools.Cast<ToolDefinition?>().ToArray();
        if (messages.Any(message => message is null)) throw new ArgumentException("Transcript cannot contain null messages.", nameof(transcript));
        if (descriptors.Any(descriptor => descriptor is null)) throw new ArgumentException("Tool descriptors cannot contain null values.", nameof(tools));

        Transcript = messages.Select(message => message!.DeepCopy()).ToArray();
        Tools = descriptors
            .Select(descriptor => new ToolDefinition(descriptor!.Name, descriptor.Description, descriptor.InputSchema, descriptor.RequiresApproval))
            .OrderBy(descriptor => descriptor.Name, StringComparer.Ordinal)
            .ToArray();
    }
}

public sealed record AgentModelResponse
{
    public IReadOnlyList<AgentContentBlock> Content { get; }
    public AgentFinishReason FinishReason { get; }

    public AgentModelResponse(IEnumerable<AgentContentBlock> content, AgentFinishReason finishReason = AgentFinishReason.Stop)
    {
        ArgumentNullException.ThrowIfNull(content);
        var blocks = content.Cast<AgentContentBlock?>().ToArray();
        if (blocks.Any(block => block is null)) throw new ArgumentException("Content cannot contain null blocks.", nameof(content));
        Content = blocks.Select(block => ContentBlockCloner.DeepCopy(block!)).ToArray();
        FinishReason = finishReason;
    }

    public string Text => string.Concat(Content.OfType<TextBlock>().Select(block => block.Text));
    public IReadOnlyList<ToolCall> ToolCalls => Content.OfType<ToolCallBlock>().Select(block => block.Call.DeepCopy()).ToArray();
}

public sealed record AgentRunOptions(
    int MaxConcurrency = 4,
    int MaxIterations = 8,
    Func<ToolCall, CancellationToken, ValueTask<ApprovalDecision>>? Approver = null,
    Func<AgentRunEvent, CancellationToken, ValueTask>? Observer = null,
    ApprovalBatchMode ApprovalMode = ApprovalBatchMode.Atomic,
    Action<Exception, int>? OnModelException = null)
{
    public int Concurrency => MaxConcurrency > 0 ? MaxConcurrency : throw new ArgumentOutOfRangeException(nameof(MaxConcurrency));
    public int Iterations => MaxIterations > 0 ? MaxIterations : throw new ArgumentOutOfRangeException(nameof(MaxIterations));
}

public sealed record AgentRunRequest(IEnumerable<TranscriptMessage> InitialMessages, IEnumerable<IAgentTool> Tools, AgentRunOptions? Options = null);

public sealed record AgentRunFailure(
    string Message,
    string? ExceptionType = null,
    Exception? Exception = null,
    ModelFailureKind? ModelFailureKind = null);

public sealed record ToolTrace(
    string CallId,
    string ToolName,
    ToolOutcome Outcome,
    TimeSpan Duration,
    string? Error = null,
    Exception? Exception = null);

public sealed record ToolResolutionSlot(ToolCall Call, ToolResult? Result, ToolTrace? Trace)
{
    public ToolResolutionSlot DeepCopy() => new(Call.DeepCopy(), Result?.DeepCopy(), Trace);
}

/// <summary>
/// Frozen incomplete tool turn. It must not be sent to a model until every slot in
/// <see cref="CurrentBatch"/> has been resolved via <see cref="IResumableAgentRunner"/>.
/// </summary>
public sealed record AgentRunCheckpoint(
    IReadOnlyList<TranscriptMessage> Transcript,
    IReadOnlyList<ToolResolutionSlot> CurrentBatch,
    IReadOnlyList<ToolResult> PriorResults,
    IReadOnlyList<ToolTrace> PriorTraces,
    int Iterations,
    int MaxIterations,
    long LastEventSequence)
{
    public AgentRunCheckpoint DeepCopy() => new(
        Transcript.Select(message => message.DeepCopy()).ToArray(),
        CurrentBatch.Select(slot => slot.DeepCopy()).ToArray(),
        PriorResults.Select(result => result.DeepCopy()).ToArray(),
        PriorTraces.ToArray(),
        Iterations,
        MaxIterations,
        LastEventSequence);
}

public sealed record AgentRunResult(
    AgentRunOutcome Outcome,
    string FinalText,
    IReadOnlyList<ToolCall> PendingCalls,
    IReadOnlyList<ToolResult> Results,
    IReadOnlyList<ToolTrace> Traces,
    IReadOnlyList<TranscriptMessage> Transcript,
    int Iterations,
    AgentRunCheckpoint? Checkpoint = null,
    AgentRunFailure? Failure = null);

public interface IAgentRunner
{
    ValueTask<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default);
}

public interface IResumableAgentRunner : IAgentRunner
{
    /// <summary>
    /// Resolves one or more previously deferred tool calls in <paramref name="checkpoint"/>.
    /// Resuming from a checkpoint always continues in <see cref="ApprovalBatchMode.Checkpointed"/>
    /// and preserves <see cref="AgentRunCheckpoint.MaxIterations"/>.
    /// </summary>
    ValueTask<AgentRunResult> ResolveAsync(
        AgentRunCheckpoint checkpoint,
        IEnumerable<IAgentTool> tools,
        IReadOnlyDictionary<string, ApprovalDecision> decisions,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves a single previously deferred tool call in <paramref name="checkpoint"/>.
    /// Resuming from a checkpoint always continues in <see cref="ApprovalBatchMode.Checkpointed"/>
    /// and preserves <see cref="AgentRunCheckpoint.MaxIterations"/>.
    /// </summary>
    ValueTask<AgentRunResult> ResolveAsync(
        AgentRunCheckpoint checkpoint,
        IEnumerable<IAgentTool> tools,
        string callId,
        ApprovalDecision decision,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default);
}
