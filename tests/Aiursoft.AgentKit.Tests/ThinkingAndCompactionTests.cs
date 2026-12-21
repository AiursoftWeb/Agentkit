using Aiursoft.AgentKit.AgentRunner;
using Aiursoft.AgentKit.AgentRunner.Compaction;
using Aiursoft.AgentKit.Messages;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AgentKit.Tests;

[TestClass]
public sealed class ThinkingAndCompactionTests
{
    private sealed class EchoTool(string name, string? responseText = null, bool approval = false) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new(name, name, approval);

        public ValueTask<JToken> ExecuteAsync(JToken arguments, CancellationToken cancellationToken) =>
            ValueTask.FromResult(responseText is null ? arguments.DeepClone() : JToken.FromObject(new { data = responseText }));
    }

    private sealed class ScriptedModel(params AgentModelResponse[] responses) : IAgentModelClient
    {
        private readonly Queue<AgentModelResponse> queue = new(responses);
        public List<AgentModelRequest> Requests { get; } = [];

        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return ValueTask.FromResult(queue.Count > 0 ? queue.Dequeue() : new AgentModelResponse([new TextBlock("done")]));
        }
    }

    private sealed class DelegateCompactor(Func<ContextCompactionContext, CancellationToken, ValueTask<ContextCompactionResult?>> handler)
        : IContextCompactor
    {
        public ValueTask<ContextCompactionResult?> CompactAsync(
            ContextCompactionContext context,
            CancellationToken cancellationToken) => handler(context, cancellationToken);
    }

    private static ToolCall Call(string id, string name = "echo") => new(id, name, JToken.Parse("{\"x\":1}"));

    [TestMethod]
    public async Task DefaultsKeepThinkingNullAndCompactionDisabled()
    {
        var model = new ScriptedModel(new AgentModelResponse([new TextBlock("plain")]));
        var result = await AgentRunnerFactory.CreateBounded(model).RunAsync(new AgentRunRequest(
            [TranscriptMessage.User("hello")],
            []));

        Assert.AreEqual(AgentRunOutcome.Completed, result.Outcome);
        Assert.AreEqual("plain", result.FinalText);
        Assert.IsNull(model.Requests.Single().Thinking);
        Assert.IsNull(result.TotalUsage);
        Assert.IsNull(result.LastInputTokens);
    }

    [TestMethod]
    public async Task ThinkingBlockIsPreservedInTranscriptExcludedFromFinalTextAndPublishedToObserver()
    {
        var thinkingOptions = new AgentThinkingOptions(ThinkingMode.Enabled, ThinkingEffort.High, BudgetTokens: 2048);
        var model = new ScriptedModel(
            new AgentModelResponse(
                [
                    new ThinkingBlock("Inspecting options.", Signature: "sig-1"),
                    new ThinkingBlock(RedactedData: "opaque-blob"),
                    new ToolCallBlock(Call("c1"))
                ],
                AgentFinishReason.ToolCalls,
                new AgentTokenUsage(120, 40, CacheReadTokens: 10, ReasoningTokens: 25)),
            new AgentModelResponse(
                [
                    new ThinkingBlock("Ready to answer.", Signature: "sig-2"),
                    new TextBlock("Final answer.")
                ],
                AgentFinishReason.Stop,
                new AgentTokenUsage(260, 30, CacheReadTokens: 80, ReasoningTokens: 15)));

        var events = new List<AgentRunEvent>();
        var result = await AgentRunnerFactory.CreateBounded(model).RunAsync(new AgentRunRequest(
            [TranscriptMessage.User("solve")],
            [new EchoTool("echo")],
            new AgentRunOptions(
                Thinking: thinkingOptions,
                Observer: (e, _) =>
                {
                    events.Add(e);
                    return ValueTask.CompletedTask;
                })));

        Assert.AreEqual(AgentRunOutcome.Completed, result.Outcome);
        Assert.AreEqual("Final answer.", result.FinalText);
        Assert.AreEqual(thinkingOptions, model.Requests[0].Thinking);
        Assert.AreEqual(ThinkingEffort.High, model.Requests[0].Thinking!.Effort);
        Assert.AreEqual(2048, model.Requests[0].Thinking!.BudgetTokens);
        Assert.AreEqual(thinkingOptions, model.Requests[1].Thinking);

        // Second request receives the intact ThinkingBlock (including Signature & RedactedData) from turn 1.
        var firstAssistantInSecondReq = model.Requests[1].Transcript.Single(m => m.Role == TranscriptRole.Assistant);
        var replayedThinking = firstAssistantInSecondReq.Content.OfType<ThinkingBlock>().ToArray();
        Assert.AreEqual(2, replayedThinking.Length);
        Assert.AreEqual("Inspecting options.", replayedThinking[0].Text);
        Assert.AreEqual("sig-1", replayedThinking[0].Signature);
        Assert.IsFalse(replayedThinking[0].IsRedacted);
        Assert.IsTrue(replayedThinking[1].IsRedacted);
        Assert.AreEqual("opaque-blob", replayedThinking[1].RedactedData);

        // Observer receives plaintext thinking via AssistantThinking without leaking signature/redacted data.
        var thinkingEvents = events.Where(e => e.Kind == AgentRunEventKind.AssistantThinking).ToArray();
        Assert.AreEqual(2, thinkingEvents.Length);
        Assert.AreEqual("Inspecting options.", thinkingEvents[0].Text);
        Assert.IsTrue(thinkingEvents[0].HasToolCalls);
        Assert.AreEqual("Ready to answer.", thinkingEvents[1].Text);
        Assert.IsFalse(thinkingEvents[1].HasToolCalls);

        // Token usage is accumulated and LastInputTokens reflects the most recent call.
        Assert.IsNotNull(result.TotalUsage);
        Assert.AreEqual(380, result.TotalUsage.InputTokens);
        Assert.AreEqual(70, result.TotalUsage.OutputTokens);
        Assert.AreEqual(450, result.TotalUsage.TotalTokens);
        Assert.AreEqual(90, result.TotalUsage.CacheReadTokens);
        Assert.AreEqual(40, result.TotalUsage.ReasoningTokens);
        Assert.AreEqual(260, result.LastInputTokens);
    }

    [TestMethod]
    public async Task ThinkingBlocksAndUsageSurviveCheckpointedPauseAndResume()
    {
        var model = new ScriptedModel(
            new AgentModelResponse(
                [
                    new ThinkingBlock("Need write approval.", Signature: "sig-pause"),
                    new ToolCallBlock(Call("w1", "write"))
                ],
                AgentFinishReason.ToolCalls,
                new AgentTokenUsage(100, 20)),
            new AgentModelResponse(
                [new TextBlock("Applied.")],
                AgentFinishReason.Stop,
                new AgentTokenUsage(180, 15)));
        var tools = new IAgentTool[] { new EchoTool("write", approval: true) };
        var options = new AgentRunOptions(
            ApprovalMode: ApprovalBatchMode.Checkpointed,
            Thinking: new AgentThinkingOptions(ThinkingMode.Adaptive, ThinkingEffort.Medium));
        var runner = AgentRunnerFactory.CreateBounded(model);

        var paused = await runner.RunAsync(new AgentRunRequest([TranscriptMessage.User("edit")], tools, options));
        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, paused.Outcome);
        Assert.IsNotNull(paused.Checkpoint);
        Assert.AreEqual(100, paused.Checkpoint.LastInputTokens);
        Assert.AreEqual(100, paused.Checkpoint.AccumulatedUsage!.InputTokens);

        var resumed = await runner.ResolveAsync(paused.Checkpoint, tools, "w1", ApprovalDecision.Execute, options);
        Assert.AreEqual(AgentRunOutcome.Completed, resumed.Outcome);
        Assert.AreEqual(280, resumed.TotalUsage!.InputTokens);
        Assert.AreEqual(35, resumed.TotalUsage.OutputTokens);
        Assert.AreEqual(180, resumed.LastInputTokens);

        var replayedAssistant = model.Requests[1].Transcript.Single(m => m.Role == TranscriptRole.Assistant);
        var replayedThinking = replayedAssistant.Content.OfType<ThinkingBlock>().Single();
        Assert.AreEqual("sig-pause", replayedThinking.Signature);
    }

    [TestMethod]
    public void TranscriptValidatorAcceptsAssistantThinkingAndRejectsThinkingInUserOrTool()
    {
        var valid = new[]
        {
            TranscriptMessage.System("sys"),
            TranscriptMessage.User("q"),
            TranscriptMessage.Assistant([new ThinkingBlock("step", Signature: "s"), new TextBlock("a")])
        };
        TranscriptValidator.Validate(valid);

        Assert.ThrowsExactly<ArgumentException>(() => TranscriptValidator.Validate([
            new TranscriptMessage(TranscriptRole.User, [new ThinkingBlock("bad")])
        ]));
        Assert.ThrowsExactly<ArgumentException>(() => TranscriptValidator.Validate([
            new TranscriptMessage(TranscriptRole.Tool, [new ThinkingBlock("bad")])
        ]));
    }

    [TestMethod]
    public async Task InvalidThinkingBudgetReturnsInvalidConfiguration()
    {
        var result = await AgentRunnerFactory.CreateBounded(new ScriptedModel()).RunAsync(new AgentRunRequest(
            [TranscriptMessage.User("hi")],
            [],
            new AgentRunOptions(Thinking: new AgentThinkingOptions(ThinkingMode.Enabled, BudgetTokens: 0))));

        Assert.AreEqual(AgentRunOutcome.InvalidConfiguration, result.Outcome);
        Assert.IsNotNull(result.Failure);
        Assert.AreEqual(nameof(ArgumentOutOfRangeException), result.Failure.ExceptionType);
    }

    [TestMethod]
    public async Task MicroContextCompactorStripsHistoricalThinkingAndCompactsOlderToolOutputs()
    {
        var bigPayload = new string('A', 200);
        var transcript = new[]
        {
            TranscriptMessage.System("rules"),
            TranscriptMessage.User("turn 1"),
            TranscriptMessage.Assistant([new ThinkingBlock("old thought", Signature: "old-sig"), new ToolCallBlock(Call("t1"))]),
            TranscriptMessage.Tool([new ToolResult("t1", "echo", ToolOutcome.Succeeded, JToken.FromObject(new { data = bigPayload }))]),
            TranscriptMessage.Assistant([new ThinkingBlock("old conclusion"), new TextBlock("answer 1")]),
            TranscriptMessage.User("turn 2"),
            TranscriptMessage.Assistant([new ThinkingBlock("active thought", Signature: "cur-sig"), new ToolCallBlock(Call("t2"))]),
            TranscriptMessage.Tool([new ToolResult("t2", "echo", ToolOutcome.Succeeded, JToken.FromObject(new { data = bigPayload }))])
        };

        var compactor = new MicroContextCompactor(keepRecentToolMessages: 1, maxToolOutputChars: 50);
        var compacted = await compactor.CompactAsync(
            new ContextCompactionContext(transcript, 2, 8, LastInputTokens: 5000, TotalUsage: null),
            CancellationToken.None);

        Assert.IsNotNull(compacted);
        TranscriptValidator.Validate(compacted.Transcript);

        // Historical thinking blocks before last User are stripped.
        Assert.AreEqual(0, compacted.Transcript[2].Content.OfType<ThinkingBlock>().Count());
        Assert.AreEqual(0, compacted.Transcript[4].Content.OfType<ThinkingBlock>().Count());

        // Active user turn thinking block is preserved intact with signature.
        var activeThinking = compacted.Transcript[6].Content.OfType<ThinkingBlock>().Single();
        Assert.AreEqual("cur-sig", activeThinking.Signature);

        // Older tool output is replaced with a compact placeholder; most recent tool output stays intact.
        var olderToolResult = compacted.Transcript[3].ToolResults.Single();
        StringAssert.Contains(olderToolResult.Output!.Value<string>(), "[compacted: echo output omitted");
        var recentToolResult = compacted.Transcript[7].ToolResults.Single();
        Assert.AreEqual(bigPayload, recentToolResult.Output!["data"]!.Value<string>());
    }

    [TestMethod]
    public async Task SlidingWindowContextCompactorPrunesWholeTurnGroupsWithoutSplittingToolPairs()
    {
        var transcript = new[]
        {
            TranscriptMessage.System("rules"),
            TranscriptMessage.User("turn 1"),
            TranscriptMessage.Assistant([new ToolCallBlock(Call("t1"))]),
            TranscriptMessage.Tool([new ToolResult("t1", "echo", ToolOutcome.Succeeded, new JValue("ok1"))]),
            TranscriptMessage.Assistant([new TextBlock("ans 1")]),
            TranscriptMessage.User("turn 2"),
            TranscriptMessage.Assistant([new TextBlock("ans 2")]),
            TranscriptMessage.User("turn 3")
        };

        var compactor = new SlidingWindowContextCompactor(keepRecentTurnGroups: 2, triggerInputTokens: 1000);
        var belowThreshold = await compactor.CompactAsync(
            new ContextCompactionContext(transcript, 1, 8, LastInputTokens: 500, TotalUsage: null),
            CancellationToken.None);
        Assert.IsNull(belowThreshold);

        var compacted = await compactor.CompactAsync(
            new ContextCompactionContext(transcript, 2, 8, LastInputTokens: 1200, TotalUsage: null),
            CancellationToken.None);
        Assert.IsNotNull(compacted);
        TranscriptValidator.Validate(compacted.Transcript);

        Assert.AreEqual(4, compacted.Transcript.Count);
        Assert.AreEqual(TranscriptRole.System, compacted.Transcript[0].Role);
        Assert.AreEqual("turn 2", compacted.Transcript[1].Content.OfType<TextBlock>().Single().Text);
        Assert.AreEqual("turn 3", compacted.Transcript[3].Content.OfType<TextBlock>().Single().Text);
    }

    [TestMethod]
    public async Task SummarizingContextCompactorInsertsMetaSummaryAndDisablesThinkingOnSummarizer()
    {
        var summarizer = new ScriptedModel(new AgentModelResponse([new TextBlock("User asked about doc A; confirmed path /a.md.")]));
        var transcript = new[]
        {
            TranscriptMessage.System("rules"),
            TranscriptMessage.User("Find doc A"),
            TranscriptMessage.Assistant([new TextBlock("Found /a.md")]),
            TranscriptMessage.User("Now edit doc B")
        };

        var compactor = new SummarizingContextCompactor(summarizer, keepRecentTurnGroups: 1);
        var compacted = await compactor.CompactAsync(
            new ContextCompactionContext(transcript, 1, 8, LastInputTokens: null, TotalUsage: null),
            CancellationToken.None);

        Assert.IsNotNull(compacted);
        TranscriptValidator.Validate(compacted.Transcript);
        Assert.AreEqual(ThinkingMode.Disabled, summarizer.Requests.Single().Thinking!.Mode);
        Assert.AreEqual(0, summarizer.Requests.Single().Tools.Count);

        Assert.AreEqual(3, compacted.Transcript.Count);
        Assert.AreEqual(TranscriptRole.System, compacted.Transcript[0].Role);
        Assert.IsTrue(compacted.Transcript[1].IsMeta);
        StringAssert.Contains(compacted.Transcript[1].Content.OfType<TextBlock>().Single().Text, "[Compacted Conversation Summary]");
        StringAssert.Contains(compacted.Transcript[1].Content.OfType<TextBlock>().Single().Text, "/a.md");
        Assert.AreEqual("Now edit doc B", compacted.Transcript[2].Content.OfType<TextBlock>().Single().Text);
    }

    [TestMethod]
    public async Task CompositeCompactorAndRunnerPublishContextCompactedEventAndRecoverFromLength()
    {
        var model = new ScriptedModel(
            new AgentModelResponse([new TextBlock("partial cut off")], AgentFinishReason.Length, new AgentTokenUsage(9000, 100)),
            new AgentModelResponse([new TextBlock("Recovered answer")], AgentFinishReason.Stop, new AgentTokenUsage(3000, 50)));

        var initial = new[]
        {
            TranscriptMessage.System("rules"),
            TranscriptMessage.User("old turn"),
            TranscriptMessage.Assistant([new ThinkingBlock("old reasoning"), new TextBlock("old answer")]),
            TranscriptMessage.User("current turn")
        };

        var compactor = new CompositeContextCompactor(
            new MicroContextCompactor(triggerInputTokens: 10_000),
            new SlidingWindowContextCompactor(keepRecentTurnGroups: 1, triggerInputTokens: 10_000));

        var events = new List<AgentRunEvent>();
        var result = await AgentRunnerFactory.CreateBounded(model).RunAsync(new AgentRunRequest(
            initial,
            [],
            new AgentRunOptions(
                Compactor: compactor,
                RetryOnLengthAfterCompaction: true,
                Observer: (e, _) =>
                {
                    events.Add(e);
                    return ValueTask.CompletedTask;
                })));

        Assert.AreEqual(AgentRunOutcome.Completed, result.Outcome);
        Assert.AreEqual("Recovered answer", result.FinalText);
        Assert.AreEqual(2, model.Requests.Count);
        Assert.AreEqual(4, model.Requests[0].Transcript.Count);
        Assert.AreEqual(2, model.Requests[1].Transcript.Count);

        var compactedEvent = events.Single(e => e.Kind == AgentRunEventKind.ContextCompacted);
        Assert.AreEqual(4, compactedEvent.MessagesBefore);
        Assert.AreEqual(2, compactedEvent.MessagesAfter);
        Assert.IsFalse(string.IsNullOrWhiteSpace(compactedEvent.Text));
        Assert.AreEqual(12_000, result.TotalUsage!.InputTokens);
        Assert.AreEqual(3_000, result.LastInputTokens);
    }

    [TestMethod]
    public async Task InvalidCompactorOutputIsRejectedWithInvalidConfiguration()
    {
        ContextCompactionContext? observedContext = null;
        var badCompactor = new DelegateCompactor((ctx, _) =>
        {
            observedContext = ctx;
            return ValueTask.FromResult<ContextCompactionResult?>(
                new ContextCompactionResult([TranscriptMessage.Tool([new ToolResult("orphan", "echo", ToolOutcome.Succeeded)])]));
        });

        var result = await AgentRunnerFactory.CreateBounded(new ScriptedModel()).RunAsync(new AgentRunRequest(
            [TranscriptMessage.User("hi")],
            [],
            new AgentRunOptions(MaxIterations: 5, Compactor: badCompactor)));

        Assert.AreEqual(AgentRunOutcome.InvalidConfiguration, result.Outcome);
        Assert.IsNotNull(result.Failure);
        StringAssert.Contains(result.Failure.Message, "Orphan");
        Assert.IsNotNull(observedContext);
        Assert.AreEqual(1, observedContext.Iteration);
        Assert.AreEqual(5, observedContext.MaxIterations);
        Assert.IsNull(observedContext.TotalUsage);
    }
}
