using Aiursoft.AgentKit.Messages;

namespace Aiursoft.AgentKit.AgentRunner;

/// <summary>
/// Unified bounded and resumable agent runner supporting both atomic and checkpointed
/// approval workflows with configurable tool concurrency, thinking options, token usage
/// accounting, optional context compaction, and full event observability.
/// </summary>
public sealed class BoundedAgentRunner(IAgentModelClient model) : IResumableAgentRunner
{
    private readonly IAgentModelClient model = model ?? throw new ArgumentNullException(nameof(model));

    public async ValueTask<AgentRunResult> RunAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var options = request.Options ?? new AgentRunOptions();
        var tools = request.Tools.ToArray();
        var state = new RunState(
            request.InitialMessages.Select(message => message.DeepCopy()).ToList(),
            [],
            [],
            iterations: 0,
            maxIterations: 0,
            sequence: 0,
            options.Observer,
            totalUsage: null,
            lastInputTokens: null);

        try
        {
            var registry = new AgentToolRunner(tools);
            TranscriptValidator.Validate(state.Transcript);
            _ = options.Concurrency;
            _ = options.Thinking?.ValidatedBudgetTokens;
            state.MaxIterations = options.Iterations;
            cancellationToken.ThrowIfCancellationRequested();

            return await RunLoopAsync(state, tools, registry, options, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return await state.CompleteAsync(AgentRunOutcome.Cancelled, cancellationToken);
        }
        catch (ArgumentException exception)
        {
            return await state.CompleteAsync(
                AgentRunOutcome.InvalidConfiguration,
                cancellationToken,
                failure: BuildFailure(exception));
        }
    }

    public ValueTask<AgentRunResult> ResolveAsync(
        AgentRunCheckpoint checkpoint,
        IEnumerable<IAgentTool> tools,
        string callId,
        ApprovalDecision decision,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentNullException.ThrowIfNull(tools);
        if (string.IsNullOrWhiteSpace(callId))
            throw new ArgumentException("Tool call id is required.", nameof(callId));

        return ResolveAsync(
            checkpoint,
            tools,
            new Dictionary<string, ApprovalDecision>(StringComparer.Ordinal) { [callId] = decision },
            options,
            cancellationToken);
    }

    public async ValueTask<AgentRunResult> ResolveAsync(
        AgentRunCheckpoint checkpoint,
        IEnumerable<IAgentTool> tools,
        IReadOnlyDictionary<string, ApprovalDecision> decisions,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(decisions);

        if (decisions.Count == 0)
            throw new ArgumentException("At least one approval decision is required.", nameof(decisions));
        if (checkpoint.CurrentBatch.Count == 0)
            throw new ArgumentException("Checkpoint contains no tool calls to resolve.", nameof(checkpoint));

        var slotIndexById = new Dictionary<string, int>(checkpoint.CurrentBatch.Count, StringComparer.Ordinal);
        for (var i = 0; i < checkpoint.CurrentBatch.Count; i++)
        {
            var id = checkpoint.CurrentBatch[i].Call.Id;
            if (!slotIndexById.TryAdd(id, i))
                throw new ArgumentException($"Checkpoint contains duplicate tool call '{id}'.", nameof(checkpoint));
        }

        foreach (var (callId, decision) in decisions)
        {
            if (decision == ApprovalDecision.Defer)
                throw new ArgumentException("A deferred call must be resolved as execute or reject.", nameof(decisions));
            if (!slotIndexById.TryGetValue(callId, out var slotIndex))
                throw new ArgumentException($"Tool call '{callId}' is not part of this checkpoint.", nameof(decisions));
            if (checkpoint.CurrentBatch[slotIndex].Result is not null)
                throw new InvalidOperationException($"Tool call '{callId}' was already resolved.");
        }

        var effectiveOptions = (options ?? new AgentRunOptions()) with { ApprovalMode = ApprovalBatchMode.Checkpointed };
        var state = new RunState(
            checkpoint.Transcript.Select(message => message.DeepCopy()).ToList(),
            checkpoint.PriorResults.Select(result => result.DeepCopy()).ToList(),
            checkpoint.PriorTraces.ToList(),
            checkpoint.Iterations,
            checkpoint.MaxIterations,
            checkpoint.LastEventSequence,
            effectiveOptions.Observer,
            checkpoint.AccumulatedUsage,
            checkpoint.LastInputTokens);

        ToolResolutionSlot[]? activeBatch = checkpoint.CurrentBatch.Select(slot => slot.DeepCopy()).ToArray();

        try
        {
            _ = effectiveOptions.Concurrency;
            _ = effectiveOptions.Iterations;
            _ = effectiveOptions.Thinking?.ValidatedBudgetTokens;
            if (checkpoint.MaxIterations <= 0)
                throw new ArgumentOutOfRangeException(nameof(checkpoint), "Checkpoint MaxIterations must be positive.");
            if (checkpoint.Iterations < 0 || checkpoint.Iterations > checkpoint.MaxIterations)
                throw new ArgumentOutOfRangeException(nameof(checkpoint), "Checkpoint Iterations is out of range.");

            var toolList = tools.ToArray();
            var registry = new AgentToolRunner(toolList);
            cancellationToken.ThrowIfCancellationRequested();

            var indicesToRun = new List<int>(decisions.Count);
            var callsToRun = new List<ToolCall>(decisions.Count);
            for (var i = 0; i < activeBatch.Length; i++)
            {
                if (decisions.ContainsKey(activeBatch[i].Call.Id))
                {
                    indicesToRun.Add(i);
                    callsToRun.Add(activeBatch[i].Call);
                }
            }

            var (resolvedResults, resolvedTraces) = await registry.RunAsync(
                callsToRun,
                decisions,
                effectiveOptions.Concurrency,
                state.PublishAsync,
                state.Iterations,
                cancellationToken);

            for (var i = 0; i < indicesToRun.Count; i++)
            {
                var slotIndex = indicesToRun[i];
                activeBatch[slotIndex] = activeBatch[slotIndex] with
                {
                    Result = resolvedResults[i].DeepCopy(),
                    Trace = resolvedTraces[i]
                };
            }

            if (activeBatch.Any(slot => slot.Result is null))
                return await state.CompleteDeferredCheckpointAsync(activeBatch, cancellationToken);

            state.Transcript.Add(TranscriptMessage.Tool(activeBatch.Select(slot => slot.Result!)));
            TranscriptValidator.Validate(state.Transcript);
            state.Results.AddRange(activeBatch.Select(slot => slot.Result!.DeepCopy()));
            state.Traces.AddRange(activeBatch.Where(slot => slot.Trace is not null).Select(slot => slot.Trace!));
            activeBatch = null;

            if (state.Iterations >= state.MaxIterations)
                return await state.CompleteAsync(AgentRunOutcome.MaxIterations, cancellationToken);

            return await RunLoopAsync(state, toolList, registry, effectiveOptions, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return await state.CompleteAsync(AgentRunOutcome.Cancelled, cancellationToken, currentBatch: activeBatch);
        }
        catch (ArgumentException exception)
        {
            return await state.CompleteAsync(
                AgentRunOutcome.InvalidConfiguration,
                cancellationToken,
                currentBatch: activeBatch,
                failure: BuildFailure(exception));
        }
    }

    private async ValueTask<AgentRunResult> RunLoopAsync(
        RunState state,
        IReadOnlyList<IAgentTool> tools,
        AgentToolRunner registry,
        AgentRunOptions options,
        CancellationToken cancellationToken)
    {
        var descriptors = tools
            .Select(tool => tool.Definition)
            .OrderBy(definition => definition.Name, StringComparer.Ordinal)
            .ToArray();

        while (state.Iterations < state.MaxIterations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            state.Iterations++;

            var compactionOutcome = await TryCompactAsync(
                state,
                options.Compactor,
                isRecoveryAfterLengthLimit: false,
                cancellationToken);
            if (compactionOutcome.Failure is not null)
            {
                return await state.CompleteAsync(
                    AgentRunOutcome.InvalidConfiguration,
                    cancellationToken,
                    failure: compactionOutcome.Failure);
            }

            var lengthRetried = false;
            AgentModelResponse response;
            while (true)
            {
                try
                {
                    response = await model.CompleteAsync(
                        new AgentModelRequest(state.Transcript, descriptors, options.Thinking),
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return await state.CompleteAsync(AgentRunOutcome.Cancelled, cancellationToken);
                }
                catch (Exception exception)
                {
                    NotifyModelException(options.OnModelException, exception, state.Iterations);
                    return await state.CompleteAsync(
                        AgentRunOutcome.ModelFailure,
                        cancellationToken,
                        failure: BuildFailure(exception, ModelFailureKind.ClientException));
                }

                state.RecordUsage(response.Usage);

                if (response.FinishReason == AgentFinishReason.Length &&
                    options.RetryOnLengthAfterCompaction &&
                    options.Compactor is not null &&
                    !lengthRetried)
                {
                    lengthRetried = true;
                    var recovery = await TryCompactAsync(
                        state,
                        options.Compactor,
                        isRecoveryAfterLengthLimit: true,
                        cancellationToken);
                    if (recovery.Failure is not null)
                    {
                        return await state.CompleteAsync(
                            AgentRunOutcome.InvalidConfiguration,
                            cancellationToken,
                            failure: recovery.Failure);
                    }

                    if (recovery.Applied)
                        continue;
                }

                break;
            }

            state.FinalText = response.Text;
            var calls = response.ToolCalls;
            var hasCalls = calls.Count > 0;
            var hasToolBlocks = response.Content.OfType<ToolCallBlock>().Any();
            var inconsistencyReason = GetInconsistencyReason(response.FinishReason, calls, hasToolBlocks);
            if (inconsistencyReason is not null)
            {
                return await state.CompleteAsync(
                    AgentRunOutcome.ModelFailure,
                    cancellationToken,
                    failure: new AgentRunFailure(inconsistencyReason, ModelFailureKind: ModelFailureKind.InconsistentResponse));
            }

            state.Transcript.Add(TranscriptMessage.Assistant(response.Content));

            var thinkingText = response.Thinking;
            if (!string.IsNullOrWhiteSpace(thinkingText))
            {
                await state.PublishAsync(new AgentRunEvent(
                    0,
                    state.Iterations,
                    AgentRunEventKind.AssistantThinking,
                    Text: thinkingText,
                    HasToolCalls: hasCalls), cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(response.Text))
            {
                await state.PublishAsync(new AgentRunEvent(0, state.Iterations, AgentRunEventKind.AssistantContent,
                    Text: response.Text,
                    HasToolCalls: hasCalls), cancellationToken);
            }

            if (response.FinishReason == AgentFinishReason.Length)
                return await state.CompleteAsync(AgentRunOutcome.Length, cancellationToken);

            if (response.FinishReason == AgentFinishReason.Refusal)
                return await state.CompleteAsync(AgentRunOutcome.Refused, cancellationToken);

            if (!hasCalls)
                return await state.CompleteAsync(AgentRunOutcome.Completed, cancellationToken);

            foreach (var call in calls)
            {
                await state.PublishAsync(new AgentRunEvent(0, state.Iterations, AgentRunEventKind.ToolCallProposed,
                    ToolCall: call.DeepCopy(),
                    ToolName: call.Name), cancellationToken);
            }

            IReadOnlyDictionary<string, ApprovalDecision> decisions;
            try
            {
                decisions = await ResolveDecisionsAsync(calls, tools, options, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return await state.CompleteAsync(AgentRunOutcome.Cancelled, cancellationToken);
            }
            catch (Exception exception)
            {
                return await state.CompleteAsync(
                    AgentRunOutcome.ApprovalFailure,
                    cancellationToken,
                    failure: BuildFailure(exception));
            }

            var deferredCalls = calls.Where(call => decisions[call.Id] == ApprovalDecision.Defer).ToArray();
            if (deferredCalls.Length > 0 && options.ApprovalMode == ApprovalBatchMode.Atomic)
            {
                foreach (var call in deferredCalls)
                {
                    await state.PublishAsync(new AgentRunEvent(0, state.Iterations, AgentRunEventKind.ToolExecutionCompleted,
                        ToolCallId: call.Id, ToolName: call.Name, ToolOutcome: ToolOutcome.Deferred), cancellationToken);
                }

                return await state.CompleteAsync(AgentRunOutcome.ApprovalDeferred, cancellationToken, pending: deferredCalls);
            }

            if (deferredCalls.Length > 0)
            {
                var runnableIndices = new List<int>(calls.Count - deferredCalls.Length);
                var runnableCalls = new List<ToolCall>(calls.Count - deferredCalls.Length);
                for (var i = 0; i < calls.Count; i++)
                {
                    if (decisions[calls[i].Id] != ApprovalDecision.Defer)
                    {
                        runnableIndices.Add(i);
                        runnableCalls.Add(calls[i]);
                    }
                }

                ToolResult[] runnableResults = [];
                ToolTrace[] runnableTraces = [];
                if (runnableCalls.Count > 0)
                {
                    (runnableResults, runnableTraces) = await registry.RunAsync(
                        runnableCalls,
                        decisions,
                        options.Concurrency,
                        state.PublishAsync,
                        state.Iterations,
                        cancellationToken);
                }

                foreach (var call in deferredCalls)
                {
                    await state.PublishAsync(new AgentRunEvent(0, state.Iterations, AgentRunEventKind.ToolExecutionCompleted,
                        ToolCallId: call.Id, ToolName: call.Name, ToolOutcome: ToolOutcome.Deferred), cancellationToken);
                }

                var runnableMap = new Dictionary<int, int>(runnableIndices.Count);
                for (var i = 0; i < runnableIndices.Count; i++)
                {
                    runnableMap[runnableIndices[i]] = i;
                }

                var slots = new ToolResolutionSlot[calls.Count];
                for (var i = 0; i < calls.Count; i++)
                {
                    slots[i] = runnableMap.TryGetValue(i, out var resultIndex)
                        ? new ToolResolutionSlot(calls[i].DeepCopy(), runnableResults[resultIndex].DeepCopy(), runnableTraces[resultIndex])
                        : new ToolResolutionSlot(calls[i].DeepCopy(), null, null);
                }

                return await state.CompleteDeferredCheckpointAsync(slots, cancellationToken);
            }

            var (batchResults, batchTraces) = await registry.RunAsync(
                calls,
                decisions,
                options.Concurrency,
                state.PublishAsync,
                state.Iterations,
                cancellationToken);
            state.Results.AddRange(batchResults.Select(result => result.DeepCopy()));
            state.Traces.AddRange(batchTraces);
            state.Transcript.Add(TranscriptMessage.Tool(batchResults));

            if (state.Iterations == state.MaxIterations)
                return await state.CompleteAsync(AgentRunOutcome.MaxIterations, cancellationToken);
        }

        return await state.CompleteAsync(AgentRunOutcome.MaxIterations, cancellationToken);
    }

    private static async ValueTask<(bool Applied, AgentRunFailure? Failure)> TryCompactAsync(
        RunState state,
        IContextCompactor? compactor,
        bool isRecoveryAfterLengthLimit,
        CancellationToken cancellationToken)
    {
        if (compactor is null)
            return (false, null);

        var messagesBefore = state.Transcript.Count;
        var snapshot = state.Transcript.Select(message => message.DeepCopy()).ToArray();
        ContextCompactionResult? compacted;
        try
        {
            compacted = await compactor.CompactAsync(
                new ContextCompactionContext(
                    snapshot,
                    state.Iterations,
                    state.MaxIterations,
                    state.LastInputTokens,
                    state.TotalUsage,
                    isRecoveryAfterLengthLimit),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return (false, BuildFailure(exception));
        }

        if (compacted is null)
            return (false, null);

        TranscriptMessage[] nextTranscript;
        try
        {
            if (compacted.Transcript is null)
                throw new ArgumentException("Context compactor returned a null transcript.");
            var rawMessages = compacted.Transcript.Cast<TranscriptMessage?>().ToArray();
            if (rawMessages.Any(message => message is null))
                throw new ArgumentException("Context compactor returned a transcript containing null messages.");
            nextTranscript = rawMessages.Select(message => message!.DeepCopy()).ToArray();
            TranscriptValidator.Validate(nextTranscript);
        }
        catch (Exception exception)
        {
            return (false, BuildFailure(exception));
        }

        state.ReplaceTranscript(nextTranscript);
        await state.PublishAsync(new AgentRunEvent(
            0,
            state.Iterations,
            AgentRunEventKind.ContextCompacted,
            Text: compacted.Summary,
            MessagesBefore: messagesBefore,
            MessagesAfter: nextTranscript.Length), cancellationToken);
        return (true, null);
    }

    private static AgentRunFailure BuildFailure(Exception exception, ModelFailureKind? modelFailureKind = null) =>
        new(
            string.IsNullOrWhiteSpace(exception.Message) ? exception.GetType().Name : exception.Message,
            exception.GetType().Name,
            exception,
            modelFailureKind);

    private static string? GetInconsistencyReason(
        AgentFinishReason finishReason,
        IReadOnlyList<ToolCall> calls,
        bool hasToolBlocks)
    {
        if (finishReason == AgentFinishReason.Stop && hasToolBlocks)
            return "Model finished with Stop but returned tool call blocks.";
        if (finishReason == AgentFinishReason.ToolCalls && calls.Count == 0)
            return "Model finished with ToolCalls but returned no tool calls.";

        var duplicateCallId = calls
            .GroupBy(call => call.Id, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1)?.Key;
        if (duplicateCallId is not null)
            return $"Model returned duplicate tool call id '{duplicateCallId}'.";

        return null;
    }

    private static void NotifyModelException(Action<Exception, int>? onModelException, Exception exception, int iteration)
    {
        if (onModelException is null) return;
        try
        {
            onModelException(exception, iteration);
        }
        catch
        {
            // Diagnostic hooks must never alter the agent's execution outcome.
        }
    }

    private static async ValueTask<IReadOnlyDictionary<string, ApprovalDecision>> ResolveDecisionsAsync(
        IReadOnlyList<ToolCall> calls,
        IReadOnlyList<IAgentTool> tools,
        AgentRunOptions options,
        CancellationToken cancellationToken)
    {
        var decisions = new Dictionary<string, ApprovalDecision>(calls.Count, StringComparer.Ordinal);
        foreach (var call in calls)
        {
            var tool = tools.FirstOrDefault(candidate => candidate.Definition.Name == call.Name);
            var decision = options.Approver is not null
                ? await options.Approver(call, cancellationToken)
                : tool?.Definition.RequiresApproval == true
                    ? ApprovalDecision.Defer
                    : ApprovalDecision.Execute;
            decisions.Add(call.Id, decision);
        }

        return decisions;
    }

    private sealed class RunState(
        List<TranscriptMessage> transcript,
        List<ToolResult> results,
        List<ToolTrace> traces,
        int iterations,
        int maxIterations,
        long sequence,
        Func<AgentRunEvent, CancellationToken, ValueTask>? observer,
        AgentTokenUsage? totalUsage,
        int? lastInputTokens)
    {
        private long currentSequence = sequence;

        public List<TranscriptMessage> Transcript { get; } = transcript;
        public List<ToolResult> Results { get; } = results;
        public List<ToolTrace> Traces { get; } = traces;
        public int Iterations { get; set; } = iterations;
        public int MaxIterations { get; set; } = maxIterations;
        public string FinalText { get; set; } = string.Empty;
        public AgentTokenUsage? TotalUsage { get; private set; } = totalUsage;
        public int? LastInputTokens { get; private set; } = lastInputTokens;

        public void ReplaceTranscript(IReadOnlyList<TranscriptMessage> nextTranscript)
        {
            Transcript.Clear();
            Transcript.AddRange(nextTranscript);
        }

        public void RecordUsage(AgentTokenUsage? usage)
        {
            if (usage is null) return;
            LastInputTokens = usage.InputTokens;
            TotalUsage = TotalUsage is null ? usage : TotalUsage + usage;
        }

        public async ValueTask PublishAsync(AgentRunEvent value, CancellationToken token)
        {
            if (observer is null) return;
            var sequenced = value with { Sequence = Interlocked.Increment(ref currentSequence) };
            try
            {
                await observer(sequenced.DeepCopy(), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Progress observers must never affect the agent's execution outcome.
            }
        }

        public AgentRunResult Build(
            AgentRunOutcome outcome,
            IReadOnlyList<ToolCall>? pending = null,
            AgentRunCheckpoint? checkpoint = null,
            IReadOnlyList<ToolResolutionSlot>? currentBatch = null,
            AgentRunFailure? failure = null)
        {
            var allResults = Results
                .Concat((currentBatch ?? []).Where(slot => slot.Result is not null).Select(slot => slot.Result!))
                .Select(result => result.DeepCopy())
                .ToArray();
            var allTraces = Traces
                .Concat((currentBatch ?? []).Where(slot => slot.Trace is not null).Select(slot => slot.Trace!))
                .ToArray();

            return new AgentRunResult(
                outcome,
                FinalText,
                (pending ?? []).Select(call => call.DeepCopy()).ToArray(),
                allResults,
                allTraces,
                Transcript.Select(message => message.DeepCopy()).ToArray(),
                Iterations,
                checkpoint?.DeepCopy(),
                failure,
                TotalUsage,
                LastInputTokens);
        }

        public async ValueTask<AgentRunResult> CompleteAsync(
            AgentRunOutcome outcome,
            CancellationToken cancellationToken,
            IReadOnlyList<ToolCall>? pending = null,
            IReadOnlyList<ToolResolutionSlot>? currentBatch = null,
            AgentRunFailure? failure = null)
        {
            try
            {
                await PublishAsync(new AgentRunEvent(
                    0,
                    Iterations,
                    AgentRunEventKind.RunCompleted,
                    RunOutcome: outcome,
                    Error: failure?.Message,
                    FailureKind: failure?.ModelFailureKind,
                    FailureExceptionType: failure?.ExceptionType), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Build(AgentRunOutcome.Cancelled, currentBatch: currentBatch);
            }

            return Build(outcome, pending, currentBatch: currentBatch, failure: failure);
        }

        public async ValueTask<AgentRunResult> CompleteDeferredCheckpointAsync(
            ToolResolutionSlot[] slots,
            CancellationToken cancellationToken)
        {
            try
            {
                await PublishAsync(new AgentRunEvent(0, Iterations, AgentRunEventKind.RunCompleted, RunOutcome: AgentRunOutcome.ApprovalDeferred), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Build(AgentRunOutcome.Cancelled, currentBatch: slots);
            }

            var checkpoint = new AgentRunCheckpoint(
                Transcript.Select(message => message.DeepCopy()).ToArray(),
                slots.Select(slot => slot.DeepCopy()).ToArray(),
                Results.Select(result => result.DeepCopy()).ToArray(),
                Traces.ToArray(),
                Iterations,
                MaxIterations,
                Interlocked.Read(ref currentSequence),
                TotalUsage,
                LastInputTokens);

            var pending = slots
                .Where(slot => slot.Result is null)
                .Select(slot => slot.Call)
                .ToArray();

            return Build(AgentRunOutcome.ApprovalDeferred, pending, checkpoint, slots);
        }
    }
}
