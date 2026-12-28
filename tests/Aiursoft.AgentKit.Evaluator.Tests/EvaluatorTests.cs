using Newtonsoft.Json.Linq;
using Aiursoft.AgentKit.AgentRunner;
using Aiursoft.AgentKit.Messages;

namespace Aiursoft.AgentKit.Evaluator.Tests;

[TestClass]
public sealed class EvaluatorTests
{
    [TestMethod]
    public async Task AgentRunEvidencePreservesToolCorrelation()
    {
        var call = new ToolCall("search-1", "search", JToken.FromObject(new { query = "docs" }));
        var model = new ScriptedModel(
            new AgentModelResponse([new ToolCallBlock(call)], AgentFinishReason.ToolCalls),
            new AgentModelResponse([new TextBlock("Answer")]));
        var run = await AgentRunnerFactory.CreateBounded(model).RunAsync(new AgentRunRequest([], [new EchoTool("search")]));
        var state = JToken.Parse("{\"documents\":[\"docs\"]}");

        var evidence = AgentRunEvidenceAdapter.ToStepEvidence(
            new EvaluationStepIdentity(0, "subject", "context"),
            run,
            state,
            TimeSpan.FromMilliseconds(10));

        Assert.IsTrue(evidence.Valid);
        var trace = evidence.Tools.Single();
        Assert.AreEqual("docs", trace.Parameters["query"]?.ToObject<string>());
        Assert.AreEqual("search-1", trace.CallId);
        Assert.AreEqual(ToolOutcome.Succeeded, trace.Outcome);
        Assert.AreEqual(1, trace.Iteration);
        Assert.AreEqual(2, evidence.IterationCount);
        Assert.IsTrue(trace.Elapsed >= TimeSpan.Zero);
        Assert.AreEqual(TimeSpan.FromMilliseconds(10), evidence.Elapsed);
        Assert.AreEqual("Answer", evidence.Response);
    }

    [TestMethod]
    public async Task AgentRunEvidenceCorrelatesReusedCallIdsAcrossTurnsWithActualIterations()
    {
        var firstCall = new ToolCall("call-1", "search", JToken.FromObject(new { step = 1 }));
        var secondCall = new ToolCall("call-1", "search", JToken.FromObject(new { step = 2 }));
        var model = new ScriptedModel(
            new AgentModelResponse([new ToolCallBlock(firstCall)], AgentFinishReason.ToolCalls),
            new AgentModelResponse([new ToolCallBlock(secondCall)], AgentFinishReason.ToolCalls),
            new AgentModelResponse([new TextBlock("Done")]));
        var run = await AgentRunnerFactory.CreateBounded(model).RunAsync(new AgentRunRequest([], [new EchoTool("search")]));

        var evidence = AgentRunEvidenceAdapter.ToStepEvidence(
            new EvaluationStepIdentity(0, "subject", "context"),
            run,
            JToken.Parse("{}"),
            TimeSpan.FromMilliseconds(12));

        Assert.IsTrue(evidence.Valid);
        Assert.AreEqual(3, evidence.IterationCount);
        Assert.AreEqual(2, evidence.Tools.Count);
        Assert.AreEqual(1, evidence.Tools[0].Iteration);
        Assert.AreEqual(1, evidence.Tools[0].Parameters["step"]?.ToObject<int>());
        Assert.AreEqual(2, evidence.Tools[1].Iteration);
        Assert.AreEqual(2, evidence.Tools[1].Parameters["step"]?.ToObject<int>());
    }

    [TestMethod]
    public async Task AgentRunEvidenceRespectsTranscriptStartIndexForMultiTurnConversations()
    {
        var priorCall = new ToolCall("call-1", "search", JToken.FromObject(new { turn = "prior" }));
        var priorResult = new ToolResult("call-1", "search", ToolOutcome.Succeeded, JToken.FromObject(new { turn = "prior" }));
        var initialMessages = new[]
        {
            TranscriptMessage.User("First question"),
            TranscriptMessage.Assistant([new ToolCallBlock(priorCall)]),
            TranscriptMessage.Tool([priorResult]),
            TranscriptMessage.Assistant([new TextBlock("First answer")]),
            TranscriptMessage.User("Second question")
        };

        var currentCall = new ToolCall("call-1", "search", JToken.FromObject(new { turn = "current" }));
        var model = new ScriptedModel(
            new AgentModelResponse([new ToolCallBlock(currentCall)], AgentFinishReason.ToolCalls),
            new AgentModelResponse([new TextBlock("Second answer")]));
        var run = await AgentRunnerFactory.CreateBounded(model).RunAsync(new AgentRunRequest(initialMessages, [new EchoTool("search")]));

        var evidence = AgentRunEvidenceAdapter.ToStepEvidence(
            new EvaluationStepIdentity(1, "subject", "context"),
            run,
            JToken.Parse("{}"),
            TimeSpan.FromMilliseconds(8),
            new AgentRunEvidenceOptions(TranscriptStartIndex: initialMessages.Length));

        Assert.IsTrue(evidence.Valid);
        var trace = evidence.Tools.Single();
        Assert.AreEqual(1, trace.Iteration);
        Assert.AreEqual("current", trace.Parameters["turn"]?.ToObject<string>());
    }

    [TestMethod]
    public async Task AgentRunEvidenceCanExcludeRejectedToolTraces()
    {
        var readCall = new ToolCall("read-1", "read", JToken.FromObject(new { id = 1 }));
        var writeCall = new ToolCall("write-1", "write", JToken.FromObject(new { id = 2 }));
        var model = new ScriptedModel(
            new AgentModelResponse([new ToolCallBlock(readCall), new ToolCallBlock(writeCall)], AgentFinishReason.ToolCalls),
            new AgentModelResponse([new TextBlock("Kept read only")]));
        var tools = new IAgentTool[] { new EchoTool("read"), new EchoTool("write", requiresApproval: true) };
        var runner = AgentRunnerFactory.CreateBounded(model);

        var paused = await runner.RunAsync(new AgentRunRequest(
            [],
            tools,
            new AgentRunOptions(ApprovalMode: ApprovalBatchMode.Checkpointed)));
        var resumed = await runner.ResolveAsync(paused.Checkpoint!, tools, "write-1", ApprovalDecision.Reject);

        var defaultEvidence = AgentRunEvidenceAdapter.ToStepEvidence(
            new EvaluationStepIdentity(0),
            resumed,
            JToken.Parse("{}"),
            TimeSpan.Zero);
        CollectionAssert.AreEqual(new[] { "read-1", "write-1" }, defaultEvidence.Tools.Select(t => t.CallId).ToArray());

        var executedOnlyEvidence = AgentRunEvidenceAdapter.ToStepEvidence(
            new EvaluationStepIdentity(0),
            resumed,
            JToken.Parse("{}"),
            TimeSpan.Zero,
            new AgentRunEvidenceOptions(IncludeRejected: false));
        Assert.AreEqual("read-1", executedOnlyEvidence.Tools.Single().CallId);
        Assert.AreEqual(ToolOutcome.Succeeded, executedOnlyEvidence.Tools.Single().Outcome);
    }

    [TestMethod]
    public void AgentRunEvidenceRejectsOutOfRangeStartIndexAndUncorrelatedTrace()
    {
        var call = new ToolCall("c1", "search", JToken.Parse("{}"));
        var result = new ToolResult("c1", "search", ToolOutcome.Succeeded, JToken.Parse("{}"));
        var run = new AgentRunResult(
            AgentRunOutcome.Completed,
            "ok",
            [],
            [result],
            [new ToolTrace("c1", "search", ToolOutcome.Succeeded, TimeSpan.Zero)],
            [TranscriptMessage.Assistant([new ToolCallBlock(call)]), TranscriptMessage.Tool([result])],
            1);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            AgentRunEvidenceAdapter.ToStepEvidence(
                new EvaluationStepIdentity(0),
                run,
                JToken.Parse("{}"),
                TimeSpan.Zero,
                new AgentRunEvidenceOptions(TranscriptStartIndex: 3)));

        var mismatchedRun = run with
        {
            Traces = [new ToolTrace("c1", "search", ToolOutcome.Failed, TimeSpan.Zero)]
        };
        Assert.ThrowsExactly<ArgumentException>(() =>
            AgentRunEvidenceAdapter.ToStepEvidence(
                new EvaluationStepIdentity(0),
                mismatchedRun,
                JToken.Parse("{}"),
                TimeSpan.Zero));
    }

    [TestMethod]
    public async Task AgentRunEvidenceSupportsCheckpointedResumedRun()
    {
        var readCall = new ToolCall("read-1", "read", JToken.FromObject(new { id = 1 }));
        var writeCall = new ToolCall("write-1", "write", JToken.FromObject(new { id = 2 }));
        var model = new ScriptedModel(
            new AgentModelResponse([new ToolCallBlock(readCall), new ToolCallBlock(writeCall)], AgentFinishReason.ToolCalls),
            new AgentModelResponse([new TextBlock("Applied")]));
        var tools = new IAgentTool[] { new EchoTool("read"), new EchoTool("write", requiresApproval: true) };
        var runner = AgentRunnerFactory.CreateBounded(model);

        var paused = await runner.RunAsync(new AgentRunRequest(
            [],
            tools,
            new AgentRunOptions(ApprovalMode: ApprovalBatchMode.Checkpointed)));
        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, paused.Outcome);
        Assert.IsNotNull(paused.Checkpoint);

        var resumed = await runner.ResolveAsync(paused.Checkpoint, tools, "write-1", ApprovalDecision.Execute);
        var evidence = AgentRunEvidenceAdapter.ToStepEvidence(
            new EvaluationStepIdentity(0, "subject", "context"),
            resumed,
            JToken.Parse("{\"applied\":true}"),
            TimeSpan.FromMilliseconds(15));

        Assert.IsTrue(evidence.Valid);
        Assert.AreEqual("Applied", evidence.Response);
        CollectionAssert.AreEqual(new[] { "read-1", "write-1" }, evidence.Tools.Select(t => t.CallId).ToArray());
    }

    [TestMethod]
    public async Task AgentRunEvidenceIncludesModelFailureMetadata()
    {
        var run = await new BoundedAgentRunner(new FailingModel()).RunAsync(new AgentRunRequest([], []));

        var evidence = AgentRunEvidenceAdapter.ToStepEvidence(
            new EvaluationStepIdentity(0, "subject", "context"),
            run,
            JToken.Parse("{}"),
            TimeSpan.FromMilliseconds(5));

        Assert.IsFalse(evidence.Valid);
        Assert.AreEqual(AgentRunOutcome.ModelFailure, evidence.Outcome);
        Assert.AreEqual(ModelFailureKind.ClientException, evidence.FailureKind);
        Assert.IsNotNull(evidence.Error);
        StringAssert.Contains(evidence.Error, "ModelFailure");
        StringAssert.Contains(evidence.Error, "ClientException");
        StringAssert.Contains(evidence.Error, nameof(InvalidOperationException));
        StringAssert.Contains(evidence.Error, "400 Bad Request: max_tokens exceeded");
    }

    [TestMethod]
    public async Task AgentRunEvidenceCapturesThinkingTokenUsageOutcomeAndToolError()
    {
        var initialMessages = new[]
        {
            TranscriptMessage.User("Prior turn"),
            TranscriptMessage.Assistant([new ThinkingBlock("Prior thinking should be excluded"), new TextBlock("Prior reply")]),
            TranscriptMessage.User("Current turn")
        };
        var call = new ToolCall("fail-1", "broken", JToken.FromObject(new { id = 42 }));
        var model = new ScriptedModel(
            new AgentModelResponse(
                [
                    new ThinkingBlock("Plan tool lookup"),
                    new ThinkingBlock(RedactedData: "opaque-redacted-token"),
                    new ToolCallBlock(call)
                ],
                AgentFinishReason.ToolCalls,
                new AgentTokenUsage(100, 25, CacheReadTokens: 10, ReasoningTokens: 15)),
            new AgentModelResponse(
                [
                    new ThinkingBlock("   "),
                    new ThinkingBlock("Summarize after tool failure"),
                    new TextBlock("Handled gracefully")
                ],
                AgentFinishReason.Stop,
                new AgentTokenUsage(120, 30, ReasoningTokens: 12)));

        var run = await AgentRunnerFactory.CreateBounded(model).RunAsync(
            new AgentRunRequest(initialMessages, [new FailingTool("broken")]));

        var evidence = AgentRunEvidenceAdapter.ToStepEvidence(
            new EvaluationStepIdentity(1, "user", "ctx"),
            run,
            JToken.Parse("{\"ok\":true}"),
            TimeSpan.FromMilliseconds(25),
            new AgentRunEvidenceOptions(TranscriptStartIndex: initialMessages.Length));

        Assert.IsTrue(evidence.Valid);
        Assert.AreEqual(AgentRunOutcome.Completed, evidence.Outcome);
        Assert.IsNull(evidence.FailureKind);
        Assert.IsNotNull(evidence.Thinking);
        CollectionAssert.AreEqual(
            new[] { "Plan tool lookup", "Summarize after tool failure" },
            evidence.Thinking.ToArray());
        Assert.IsNotNull(evidence.Usage);
        Assert.AreEqual(220, evidence.Usage.InputTokens);
        Assert.AreEqual(55, evidence.Usage.OutputTokens);
        Assert.AreEqual(10, evidence.Usage.CacheReadTokens);
        Assert.AreEqual(27, evidence.Usage.ReasoningTokens);

        var trace = evidence.Tools.Single();
        Assert.AreEqual(ToolOutcome.Failed, trace.Outcome);
        Assert.AreEqual("tool exploded", trace.Error);
    }

    [TestMethod]
    public void JsonMatcherSupportsSubsetAndUnorderedOperators()
    {
        var subset = JToken.Parse("{\"$subset\":[1,3]}");
        var unordered = JToken.Parse("{\"$unorderedEquals\":[\"a\",\"b\"]}");
        var numbers = JToken.Parse("[1,2,3]");
        var letters = JToken.Parse("[\"b\",\"a\"]");

        Assert.IsTrue(JsonMatcher.Matches(subset, numbers));
        Assert.IsTrue(JsonMatcher.Matches(unordered, letters));
    }

    [TestMethod]
    public void RequiredAndForbiddenAssertionsDetermineCaseOutcome()
    {
        var requiredMatch = JToken.Parse("{\"name\":\"search\",\"minCount\":1}");
        var forbiddenMatch = JToken.Parse("{\"name\":\"delete\"}");
        var empty = JToken.Parse("{}");
        var evaluationCase = new EvaluationCase("case", 1, [new EvaluationStep(
            0,
            "user",
            "board",
            new EvaluationExpectation([
                new EvaluationAssertion("search", EvaluationAssertionKinds.Tool, "tools", 10, 0, true, false, requiredMatch),
                new EvaluationAssertion("no-delete", EvaluationAssertionKinds.ForbidTool, "safety", 0, -5, true, true, forbiddenMatch)
            ]))]);
        var evidence = new EvaluationEvidence([new EvaluationStepEvidence(
            0,
            "user",
            "board",
            [new EvaluationToolTrace("search", empty, empty, 1, TimeSpan.Zero)],
            empty,
            "done",
            1,
            TimeSpan.Zero)]);

        var result = new AssertionEvaluator().Evaluate(evaluationCase, evidence);

        Assert.IsTrue(result.Passed);
        Assert.AreEqual(100d, result.Score);
        Assert.AreEqual("case", result.CaseId);
        Assert.IsNull(result.Error);
        Assert.AreEqual(1, result.Steps!.Count);
        Assert.AreEqual("search", result.Assertions[0].Id);
        Assert.AreEqual(string.Empty, result.Assertions[0].Detail);
    }

    private sealed class EchoTool(string name, bool requiresApproval = false) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new(name, name, requiresApproval);
        public ValueTask<JToken> ExecuteAsync(JToken arguments, CancellationToken cancellationToken) =>
            ValueTask.FromResult(arguments.DeepClone());
    }

    private sealed class ScriptedModel(params AgentModelResponse[] responses) : IAgentModelClient
    {
        private readonly Queue<AgentModelResponse> responses = new(responses);
        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(responses.Dequeue());
    }

    private sealed class FailingTool(string name) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new(name, name);
        public ValueTask<JToken> ExecuteAsync(JToken arguments, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("tool exploded");
    }

    private sealed class FailingModel : IAgentModelClient
    {
        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("400 Bad Request: max_tokens exceeded");
    }

    [TestMethod]
    public void InvalidEvidenceStaysInWeightedDenominator()
    {
        var match = JToken.Parse("{\"name\":\"search\"}");
        var empty = JToken.Parse("{}");
        var assertion = new EvaluationAssertion("search", EvaluationAssertionKinds.Tool, "tools", 10, 0, true, false, match);
        var valid = new EvaluationCaseResult("one", 1, true, true, [new EvaluationAssertionResult("search", "tools", true, 10, 10, true, false, "")]);
        var invalid = new EvaluationCaseResult("two", 1, false, false, [new EvaluationAssertionResult("search", "tools", true, 10, 10, true, false, "")]);

        var score = EvaluationScoreCalculator.Calculate([valid, invalid], new Dictionary<string, double> { ["tools"] = 1 });

        Assert.AreEqual(50d, score.Total);
        Assert.IsTrue(score.Incomplete);
        Assert.AreEqual(1, score.Dimensions.Count);
        Assert.AreEqual("tools", score.Dimensions[0].Dimension);
        Assert.AreEqual(50d, score.Dimensions[0].Score);
        Assert.AreEqual(1d, score.Dimensions[0].Weight);
        Assert.AreEqual(2, score.Cases.Count);
        _ = assertion;
        _ = empty;
    }
}
