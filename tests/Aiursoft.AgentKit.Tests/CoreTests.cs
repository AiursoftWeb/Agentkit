using Newtonsoft.Json.Linq;
using Aiursoft.AgentKit.AgentRunner;
using Aiursoft.AgentKit.Messages;

namespace Aiursoft.AgentKit.Tests;

[TestClass]
public sealed class CoreTests
{
    private sealed class Tool : IAgentTool
    {
        public ToolDefinition Definition { get; }
        public int CallCount;
        private readonly bool fail;

        public Tool(string name, bool approval = false, bool fail = false)
        {
            Definition = new(name, name, approval);
            this.fail = fail;
        }

        public ValueTask<JToken> ExecuteAsync(JToken a, CancellationToken c)
        {
            Interlocked.Increment(ref CallCount);
            if (fail) throw new InvalidOperationException("secret");
            return ValueTask.FromResult(a.DeepClone());
        }
    }

    private sealed class BarrierTool(string name, TaskCompletionSource<bool> bothStarted, CountdownEvent entered) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new(name, name);

        public async ValueTask<JToken> ExecuteAsync(JToken arguments, CancellationToken cancellationToken)
        {
            if (entered.Signal())
                bothStarted.TrySetResult(true);

            var winner = await Task.WhenAny(bothStarted.Task, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken));
            Assert.AreSame(bothStarted.Task, winner, "Expected sibling read tools to execute concurrently.");
            return arguments.DeepClone();
        }
    }

    private sealed class Model : IAgentModelClient
    {
        private readonly Queue<AgentModelResponse> responses;
        public List<AgentModelRequest> Requests = [];

        public Model(params AgentModelResponse[] r)
        {
            responses = new(r);
        }

        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest q, CancellationToken c)
        {
            Requests.Add(q);
            return ValueTask.FromResult(responses.Count > 0 ? responses.Dequeue() : new AgentModelResponse([new TextBlock("done")]));
        }
    }

    private sealed class ContextTool(string name, bool requiresApproval = false) : IAgentTool, IAgentToolExecutionObserver
    {
        public ToolDefinition Definition { get; } = new(name, name, requiresApproval);
        public List<AgentToolExecutionContext> Contexts { get; } = [];
        public AgentToolExecutionContext? Context => Contexts.LastOrDefault();

        public void SetExecutionContext(AgentToolExecutionContext context) => Contexts.Add(context);

        public ValueTask<JToken> ExecuteAsync(JToken arguments, CancellationToken cancellationToken)
        {
            Assert.IsNotNull(Context);
            return ValueTask.FromResult(arguments.DeepClone());
        }
    }

    private sealed class ThrowingModel : IAgentModelClient
    {
        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest r, CancellationToken c) =>
            throw new InvalidOperationException("secret");
    }

    private sealed class AgentModelClientWrapper(IAgentModelClient inner) : IAgentModelClient
    {
        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken) =>
            inner.CompleteAsync(request, cancellationToken);
    }

    private sealed class CancellingModel(CancellationTokenSource source) : IAgentModelClient
    {
        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken)
        {
            source.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new AgentModelResponse([new TextBlock("never")]));
        }
    }

    private sealed class CancellingTool(CancellationTokenSource source) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("echo", "echo");

        public ValueTask<JToken> ExecuteAsync(JToken arguments, CancellationToken cancellationToken)
        {
            source.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(arguments);
        }
    }

    private static ToolCall Call(string id, string name = "echo") => new(id, name, JToken.Parse("{\"x\":1}"));
    private static AgentModelResponse Calls(params ToolCall[] calls) => new(calls.Select(x => (AgentContentBlock)new ToolCallBlock(x)), AgentFinishReason.ToolCalls);

    [TestMethod]
    public async Task PlainText()
    {
        var r = await AgentRunnerFactory.CreateBounded(new Model(new AgentModelResponse([new TextBlock("ok")]))).RunAsync(new AgentRunRequest([], []));
        Assert.AreEqual(AgentRunOutcome.Completed, r.Outcome);
    }

    [TestMethod]
    public async Task SingleTool()
    {
        var r = await new BoundedAgentRunner(new Model(Calls(Call("a")), new AgentModelResponse([new TextBlock("done")]))).RunAsync(new AgentRunRequest([], [new Tool("echo")]));
        Assert.AreEqual(ToolOutcome.Succeeded, r.Results[0].Outcome);
        Assert.AreEqual(ToolOutcome.Succeeded, r.Traces[0].Outcome);
        Assert.AreEqual(1, r.Transcript.Count(x => x.Role == TranscriptRole.Tool));
        Assert.IsTrue(r.Transcript.Single(x => x.Role == TranscriptRole.Tool).IsMeta);
        Assert.IsTrue(r.Transcript.Where(x => x.Role == TranscriptRole.Assistant).All(x => !x.IsMeta));
    }

    [TestMethod]
    public async Task ParallelOrderOneMessage()
    {
        var m = new Model(Calls(Call("b"), Call("a")), new AgentModelResponse([new TextBlock("done")]));
        var r = await new BoundedAgentRunner(m).RunAsync(new AgentRunRequest([], [new Tool("echo")]));
        CollectionAssert.AreEqual(new[] { "b", "a" }, r.Results.Select(x => x.CallId).ToArray());
        Assert.AreEqual(1, r.Transcript.Count(x => x.Role == TranscriptRole.Tool));
    }

    [TestMethod]
    public async Task SortedDescriptors()
    {
        var m = new Model(new AgentModelResponse([new TextBlock("done")]));
        await new BoundedAgentRunner(m).RunAsync(new AgentRunRequest([], [new Tool("z"), new Tool("a")]));
        CollectionAssert.AreEqual(new[] { "a", "z" }, m.Requests[0].Tools.Select(x => x.Name).ToArray());
    }

    [TestMethod]
    public async Task UnknownSiblingRecovery()
    {
        var r = await new BoundedAgentRunner(new Model(Calls(Call("u", "missing"), Call("ok", "ok")), new AgentModelResponse([new TextBlock("done")]))).RunAsync(new AgentRunRequest([], [new Tool("ok")]));
        Assert.AreEqual(2, r.Results.Count);
        Assert.AreEqual(ToolOutcome.Failed, r.Results[0].Outcome);
        Assert.AreEqual(ToolOutcome.Succeeded, r.Results[1].Outcome);
    }

    [TestMethod]
    public async Task ExceptionRedactedInModelResultButPreservedInTraceAndEvent()
    {
        var events = new List<AgentRunEvent>();
        var r = await new BoundedAgentRunner(new Model(Calls(Call("x")), new AgentModelResponse([new TextBlock("done")]))).RunAsync(
            new AgentRunRequest(
                [],
                [new Tool("echo", fail: true)],
                new AgentRunOptions(Observer: (e, _) =>
                {
                    events.Add(e);
                    return ValueTask.CompletedTask;
                })));
        Assert.IsFalse(r.Results[0].Error?.Contains("secret") == true);
        Assert.AreEqual("secret", r.Traces[0].Error);
        Assert.IsInstanceOfType<InvalidOperationException>(r.Traces[0].Exception);
        var completedEvent = events.Single(e => e.Kind == AgentRunEventKind.ToolExecutionCompleted);
        Assert.AreEqual(ToolOutcome.Failed, completedEvent.ToolOutcome);
        Assert.AreEqual("secret", completedEvent.Error);
        Assert.AreEqual(nameof(InvalidOperationException), completedEvent.FailureExceptionType);
    }

    [TestMethod]
    public async Task ModelFailure()
    {
        Exception? observedException = null;
        var observedIteration = 0;
        var events = new List<AgentRunEvent>();
        var r = await new BoundedAgentRunner(new ThrowingModel()).RunAsync(new AgentRunRequest(
            [],
            [],
            new AgentRunOptions(
                Observer: (e, _) =>
                {
                    events.Add(e);
                    return ValueTask.CompletedTask;
                },
                OnModelException: (ex, iter) =>
                {
                    observedException = ex;
                    observedIteration = iter;
                })));
        Assert.AreEqual(AgentRunOutcome.ModelFailure, r.Outcome);
        Assert.IsNotNull(r.Failure);
        Assert.AreEqual(ModelFailureKind.ClientException, r.Failure.ModelFailureKind);
        Assert.AreEqual(nameof(InvalidOperationException), r.Failure.ExceptionType);
        Assert.AreEqual("secret", r.Failure.Message);
        Assert.AreSame(observedException, r.Failure.Exception);
        Assert.AreEqual(1, observedIteration);
        var completed = events.Single(e => e.Kind == AgentRunEventKind.RunCompleted);
        Assert.AreEqual(AgentRunOutcome.ModelFailure, completed.RunOutcome);
        Assert.AreEqual(ModelFailureKind.ClientException, completed.FailureKind);
        Assert.AreEqual(nameof(InvalidOperationException), completed.FailureExceptionType);
        Assert.AreEqual("secret", completed.Error);
    }

    [TestMethod]
    public async Task OnModelExceptionHookFailureDoesNotEscape()
    {
        var r = await new BoundedAgentRunner(new ThrowingModel()).RunAsync(new AgentRunRequest(
            [],
            [],
            new AgentRunOptions(OnModelException: (_, _) => throw new InvalidOperationException("hook boom"))));
        Assert.AreEqual(AgentRunOutcome.ModelFailure, r.Outcome);
        Assert.IsNotNull(r.Failure);
        Assert.AreEqual(ModelFailureKind.ClientException, r.Failure.ModelFailureKind);
        Assert.AreEqual(nameof(InvalidOperationException), r.Failure.ExceptionType);
        Assert.AreEqual("secret", r.Failure.Message);
    }

    [TestMethod]
    public async Task ExactMax()
    {
        var r = await new BoundedAgentRunner(new Model(Calls(Call("a")), Calls(Call("b")))).RunAsync(new AgentRunRequest([], [new Tool("echo")], new(MaxIterations: 2)));
        Assert.AreEqual(AgentRunOutcome.MaxIterations, r.Outcome);
        Assert.AreEqual(2, r.Iterations);
    }

    [TestMethod]
    public async Task ApprovalAtomic()
    {
        var a = new Tool("echo");
        var b = new Tool("ask", approval: true);
        var r = await new BoundedAgentRunner(new Model(Calls(Call("a"), Call("b", "ask")))).RunAsync(new AgentRunRequest([], [a, b]));
        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, r.Outcome);
        Assert.IsNull(r.Checkpoint);
        Assert.AreEqual("b", r.PendingCalls.Single().Id);
        Assert.AreEqual("ask", r.PendingCalls.Single().Name);
        Assert.AreEqual(0, a.CallCount);
        Assert.AreEqual(0, r.Transcript.Count(x => x.Role == TranscriptRole.Tool));
    }

    [TestMethod]
    public async Task DuplicateNames()
    {
        var events = new List<AgentRunEvent>();
        var result = await new BoundedAgentRunner(new Model()).RunAsync(new AgentRunRequest(
            [],
            [new Tool("x"), new Tool("x")],
            new AgentRunOptions(Observer: (e, _) =>
            {
                events.Add(e);
                return ValueTask.CompletedTask;
            })));
        Assert.AreEqual(AgentRunOutcome.InvalidConfiguration, result.Outcome);
        Assert.IsNotNull(result.Failure);
        Assert.AreEqual(nameof(ArgumentException), result.Failure.ExceptionType);
        Assert.IsInstanceOfType<ArgumentException>(result.Failure.Exception);
        StringAssert.Contains(result.Failure.Message, "unique");
        var completed = events.Single(e => e.Kind == AgentRunEventKind.RunCompleted);
        Assert.AreEqual(AgentRunOutcome.InvalidConfiguration, completed.RunOutcome);
        Assert.AreEqual(nameof(ArgumentException), completed.FailureExceptionType);
        StringAssert.Contains(completed.Error, "unique");
    }

    [TestMethod]
    public async Task InvalidOptionsPropagatesFailureDetails()
    {
        var result = await new BoundedAgentRunner(new Model()).RunAsync(new AgentRunRequest(
            [],
            [],
            new AgentRunOptions(MaxConcurrency: 0)));
        Assert.AreEqual(AgentRunOutcome.InvalidConfiguration, result.Outcome);
        Assert.IsNotNull(result.Failure);
        Assert.AreEqual(nameof(ArgumentOutOfRangeException), result.Failure.ExceptionType);
        Assert.IsInstanceOfType<ArgumentOutOfRangeException>(result.Failure.Exception);
        StringAssert.Contains(result.Failure.Message, "MaxConcurrency");
    }

    [TestMethod]
    public void TranscriptInvalid()
    {
        Assert.Throws<ArgumentException>(() => TranscriptValidator.Validate([TranscriptMessage.Tool([new ToolResult("x", "e", ToolOutcome.Failed)])]));
        Assert.Throws<ArgumentException>(() => TranscriptValidator.Validate([TranscriptMessage.Assistant([new ToolCallBlock(Call("x"))])]));
    }

    [TestMethod]
    public void TranscriptToolDefaultsToIsMetaTrueAndSurvivesCloning()
    {
        var call = Call("x");
        var defaultTool = TranscriptMessage.Tool([new ToolResult("x", "echo", ToolOutcome.Succeeded)]);
        var explicitFalseTool = TranscriptMessage.Tool([new ToolResult("x", "echo", ToolOutcome.Succeeded)], isMeta: false);
        var transcript = new[] { TranscriptMessage.User("question"), TranscriptMessage.Assistant([new ToolCallBlock(call)]), defaultTool };
        TranscriptValidator.Validate(transcript);
        Assert.IsFalse(transcript[0].IsMeta);
        Assert.IsFalse(transcript[1].IsMeta);
        Assert.IsTrue(defaultTool.IsMeta);
        Assert.IsTrue(defaultTool.DeepCopy().IsMeta);
        Assert.IsFalse(explicitFalseTool.IsMeta);
    }

    [TestMethod]
    public void JsonClone()
    {
        var source = JObject.Parse("{\"x\":2}");
        var call = new ToolCall("x", "e", source);
        source["x"] = 3;
        Assert.AreEqual(2, call.Arguments["x"]!.Value<int>());
    }

    [TestMethod]
    public async Task FinishReasons()
    {
        var l = await new BoundedAgentRunner(new Model(new AgentModelResponse([new TextBlock("x")], AgentFinishReason.Length))).RunAsync(new AgentRunRequest([], []));
        var f = await new BoundedAgentRunner(new Model(new AgentModelResponse([new TextBlock("x")], AgentFinishReason.Refusal))).RunAsync(new AgentRunRequest([], []));
        Assert.AreEqual(AgentRunOutcome.Length, l.Outcome);
        Assert.AreEqual(AgentRunOutcome.Refused, f.Outcome);
    }

    [TestMethod]
    public async Task ApprovalCallbackRunsOnceAndRejectPairsWithTrace()
    {
        var callbackCount = 0;
        var model = new Model(Calls(Call("a")), new AgentModelResponse([new TextBlock("done")]));
        var result = await new BoundedAgentRunner(new AgentModelClientWrapper(model)).RunAsync(
            new AgentRunRequest([], [new Tool("echo")], new(Approver: (_, _) => { callbackCount++; return ValueTask.FromResult(ApprovalDecision.Reject); })));
        Assert.AreEqual(1, callbackCount);
        Assert.AreEqual(ToolOutcome.Rejected, result.Results[0].Outcome);
        Assert.AreEqual(ToolOutcome.Rejected, result.Traces.Single().Outcome);
    }

    [TestMethod]
    public async Task CancellationBeforeModelReturnsCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var result = await new BoundedAgentRunner(new Model(new AgentModelResponse([new TextBlock("ignored")]))).RunAsync(new AgentRunRequest([], []), cancellation.Token);
        Assert.AreEqual(AgentRunOutcome.Cancelled, result.Outcome);
    }

    [TestMethod]
    public async Task CancellationDuringModelReturnsActualIterations()
    {
        using var cancellation = new CancellationTokenSource();
        var model = new CancellingModel(cancellation);
        var result = await new BoundedAgentRunner(model).RunAsync(new AgentRunRequest([], []), cancellation.Token);
        Assert.AreEqual(AgentRunOutcome.Cancelled, result.Outcome);
        Assert.AreEqual(1, result.Iterations);
    }

    [TestMethod]
    public async Task CancellationDuringToolReturnsActualIterations()
    {
        using var cancellation = new CancellationTokenSource();
        var tool = new CancellingTool(cancellation);
        var result = await new BoundedAgentRunner(new Model(Calls(Call("x")))).RunAsync(new AgentRunRequest([], [tool]), cancellation.Token);
        Assert.AreEqual(AgentRunOutcome.Cancelled, result.Outcome);
        Assert.AreEqual(1, result.Iterations);
    }

    [TestMethod]
    public void ResponseDeepCopiesBlocksAndRejectsNulls()
    {
        var source = JObject.Parse("{\"x\":3}");
        var response = new AgentModelResponse([new ToolCallBlock(new ToolCall("x", "echo", source))]);
        source["x"] = 4;
        Assert.AreEqual(3, response.ToolCalls[0].Arguments["x"]!.Value<int>());
        Assert.Throws<ArgumentException>(() => new AgentModelResponse([null!]));
        Assert.Throws<ArgumentException>(() => new AgentModelRequest([null!], []));
        Assert.Throws<ArgumentException>(() => new AgentModelRequest([], [null!]));
    }

    [TestMethod]
    public async Task StopWithCallsIsModelFailure()
    {
        var response = new AgentModelResponse([new ToolCallBlock(Call("x"))]);
        var result = await new BoundedAgentRunner(new Model(response)).RunAsync(new AgentRunRequest([], []));
        Assert.AreEqual(AgentRunOutcome.ModelFailure, result.Outcome);
        Assert.IsNotNull(result.Failure);
        Assert.AreEqual(ModelFailureKind.InconsistentResponse, result.Failure.ModelFailureKind);
        Assert.IsNull(result.Failure.ExceptionType);
        StringAssert.Contains(result.Failure.Message, "Stop");
    }

    [TestMethod]
    public async Task ToolCallsFinishReasonWithoutCallsIsModelFailure()
    {
        var response = new AgentModelResponse([new TextBlock("missing calls")], AgentFinishReason.ToolCalls);
        var result = await new BoundedAgentRunner(new Model(response)).RunAsync(new AgentRunRequest([], []));
        Assert.AreEqual(AgentRunOutcome.ModelFailure, result.Outcome);
        Assert.IsNotNull(result.Failure);
        Assert.AreEqual(ModelFailureKind.InconsistentResponse, result.Failure.ModelFailureKind);
        StringAssert.Contains(result.Failure.Message, "ToolCalls");
    }

    [TestMethod]
    public async Task DuplicateCallIdsInSingleTurnReturnsModelFailure()
    {
        var response = Calls(Call("dup"), Call("dup"));
        var result = await new BoundedAgentRunner(new Model(response)).RunAsync(new AgentRunRequest([], [new Tool("echo")]));
        Assert.AreEqual(AgentRunOutcome.ModelFailure, result.Outcome);
        Assert.IsNotNull(result.Failure);
        Assert.AreEqual(ModelFailureKind.InconsistentResponse, result.Failure.ModelFailureKind);
        Assert.IsNull(result.Failure.ExceptionType);
        StringAssert.Contains(result.Failure.Message, "dup");
    }

    [TestMethod]
    public async Task ApproverExceptionPropagatesFullFailureDetails()
    {
        var events = new List<AgentRunEvent>();
        var result = await new BoundedAgentRunner(new Model(Calls(Call("a")))).RunAsync(new AgentRunRequest(
            [],
            [new Tool("echo")],
            new AgentRunOptions(
                Approver: (_, _) => throw new UnauthorizedAccessException("missing policy scope"),
                Observer: (e, _) =>
                {
                    events.Add(e);
                    return ValueTask.CompletedTask;
                })));
        Assert.AreEqual(AgentRunOutcome.ApprovalFailure, result.Outcome);
        Assert.IsNotNull(result.Failure);
        Assert.IsNull(result.Failure.ModelFailureKind);
        Assert.AreEqual(nameof(UnauthorizedAccessException), result.Failure.ExceptionType);
        Assert.AreEqual("missing policy scope", result.Failure.Message);
        Assert.IsInstanceOfType<UnauthorizedAccessException>(result.Failure.Exception);
        var completed = events.Single(e => e.Kind == AgentRunEventKind.RunCompleted);
        Assert.AreEqual(AgentRunOutcome.ApprovalFailure, completed.RunOutcome);
        Assert.AreEqual("missing policy scope", completed.Error);
    }

    [TestMethod]
    public void TranscriptRoleValidationRejectsToolContentInUserMessage()
    {
        Assert.Throws<ArgumentException>(() => TranscriptValidator.Validate([
            new TranscriptMessage(TranscriptRole.User, [new ToolCallBlock(Call("x"))])
        ]));
    }

    [TestMethod]
    public async Task ObserverPublishesCausalToolActivityWithClonedArguments()
    {
        var call = new ToolCall("search-1", "echo", JObject.Parse("{\"query\":\"quartz\"}"));
        var events = new List<AgentRunEvent>();
        var model = new Model(
            new AgentModelResponse([new TextBlock("I will search."), new ToolCallBlock(call)], AgentFinishReason.ToolCalls),
            new AgentModelResponse([new TextBlock("Answer")]));

        var result = await new BoundedAgentRunner(model).RunAsync(new AgentRunRequest(
            [],
            [new Tool("echo")],
            new AgentRunOptions(Observer: (agentEvent, _) =>
            {
                events.Add(agentEvent);
                return ValueTask.CompletedTask;
            })));

        CollectionAssert.AreEqual(
            new[]
            {
                AgentRunEventKind.AssistantContent,
                AgentRunEventKind.ToolCallProposed,
                AgentRunEventKind.ToolExecutionStarted,
                AgentRunEventKind.ToolExecutionCompleted,
                AgentRunEventKind.AssistantContent,
                AgentRunEventKind.RunCompleted
            },
            events.Select(agentEvent => agentEvent.Kind).ToArray());
        CollectionAssert.AreEqual(
            Enumerable.Range(1, events.Count).Select(value => (long)value).ToArray(),
            events.Select(agentEvent => agentEvent.Sequence).ToArray());
        var assistantContent = events.Single(agentEvent => agentEvent.Kind == AgentRunEventKind.AssistantContent && agentEvent.Iteration == 1);
        Assert.AreEqual("I will search.", assistantContent.Text);
        Assert.IsTrue(assistantContent.HasToolCalls);
        Assert.AreEqual("echo", events.Single(agentEvent => agentEvent.Kind == AgentRunEventKind.ToolCallProposed).ToolName);
        Assert.AreEqual("search-1", events.Single(agentEvent => agentEvent.Kind == AgentRunEventKind.ToolExecutionStarted).ToolCallId);
        Assert.AreEqual("echo", events.Single(agentEvent => agentEvent.Kind == AgentRunEventKind.ToolExecutionStarted).ToolName);
        var completedTool = events.Single(agentEvent => agentEvent.Kind == AgentRunEventKind.ToolExecutionCompleted);
        Assert.AreEqual("search-1", completedTool.ToolCallId);
        Assert.AreEqual("echo", completedTool.ToolName);
        Assert.AreEqual(ToolOutcome.Succeeded, completedTool.ToolOutcome);
        Assert.AreEqual("quartz", events.Single(agentEvent => agentEvent.Kind == AgentRunEventKind.ToolCallProposed)
            .ToolCall!.Arguments["query"]?.ToObject<string>());
        Assert.AreEqual(AgentRunOutcome.Completed, events.Single(agentEvent => agentEvent.Kind == AgentRunEventKind.RunCompleted).RunOutcome);
        Assert.AreEqual(AgentRunOutcome.Completed, result.Outcome);
    }

    [TestMethod]
    public async Task ToolExecutionContextIsSuppliedBeforeExecution()
    {
        var tool = new ContextTool("echo");
        var result = await new BoundedAgentRunner(new Model(Calls(Call("context-1")), new AgentModelResponse([new TextBlock("done")]))).RunAsync(new AgentRunRequest([], [tool]));

        Assert.AreEqual(AgentRunOutcome.Completed, result.Outcome);
        Assert.IsNotNull(tool.Context);
        Assert.AreEqual("context-1", tool.Context.ToolCallId);
        Assert.AreEqual("echo", tool.Context.ToolName);
        Assert.AreEqual(1, tool.Context.Iteration);
    }

    [TestMethod]
    public async Task ObserverFailureDoesNotChangeAgentOutcome()
    {
        var result = await new BoundedAgentRunner(new Model(new AgentModelResponse([new TextBlock("ok")]))).RunAsync(
            new AgentRunRequest([], [], new AgentRunOptions(Observer: (_, _) =>
                ValueTask.FromException(new InvalidOperationException("observer failure")))));

        Assert.AreEqual(AgentRunOutcome.Completed, result.Outcome);
    }

    [TestMethod]
    public async Task CheckpointedModeExecutesReadBeforeDeferringWrite()
    {
        var read = new Tool("read");
        var write = new Tool("write", approval: true);
        var runner = AgentRunnerFactory.CreateBounded(new Model(Calls(Call("read-1", "read"), Call("write-1", "write"))));

        var result = await runner.RunAsync(new AgentRunRequest(
            [],
            [read, write],
            new AgentRunOptions(MaxConcurrency: 1, ApprovalMode: ApprovalBatchMode.Checkpointed)));

        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, result.Outcome);
        Assert.AreEqual(1, read.CallCount);
        Assert.AreEqual(0, write.CallCount);
        Assert.IsNotNull(result.Checkpoint);
        Assert.AreEqual("write-1", result.PendingCalls.Single().Id);
        Assert.AreEqual(ToolOutcome.Succeeded, result.Results.Single().Outcome);
        Assert.AreEqual("read-1", result.Traces.Single().CallId);
        Assert.AreEqual(ToolOutcome.Succeeded, result.Checkpoint.CurrentBatch.Single(item => item.Call.Id == "read-1").Result!.Outcome);
        Assert.IsNull(result.Checkpoint.CurrentBatch.Single(item => item.Call.Id == "write-1").Result);
        Assert.AreEqual(0, result.Transcript.Count(message => message.Role == TranscriptRole.Tool));
    }

    [TestMethod]
    public async Task CheckpointedModeResolvesOnlyPendingCallThenContinuesWithIsMetaTrue()
    {
        var read = new Tool("read");
        var write = new Tool("write", approval: true);
        var model = new Model(
            Calls(Call("read-1", "read"), Call("write-1", "write")),
            new AgentModelResponse([new TextBlock("done")]));
        var runner = AgentRunnerFactory.CreateBounded(model);
        var options = new AgentRunOptions(MaxConcurrency: 1, ApprovalMode: ApprovalBatchMode.Checkpointed);

        var paused = await runner.RunAsync(new AgentRunRequest([], [read, write], options));
        var resumed = await runner.ResolveAsync(paused.Checkpoint!, [read, write], "write-1", ApprovalDecision.Execute, options);

        Assert.AreEqual(AgentRunOutcome.Completed, resumed.Outcome);
        Assert.IsNull(resumed.Checkpoint);
        Assert.AreEqual("done", resumed.FinalText);
        Assert.AreEqual(2, resumed.Iterations);
        Assert.AreEqual(1, read.CallCount, "The executed read must not replay after approval.");
        Assert.AreEqual(1, write.CallCount);
        var toolMessage = resumed.Transcript.Single(message => message.Role == TranscriptRole.Tool);
        Assert.IsTrue(toolMessage.IsMeta);
        CollectionAssert.AreEqual(new[] { "read-1", "write-1" }, toolMessage.ToolResults.Select(result => result.CallId).ToArray());
        CollectionAssert.AreEqual(new[] { "read-1", "write-1" }, resumed.Results.Select(result => result.CallId).ToArray());
        CollectionAssert.AreEqual(new[] { "read-1", "write-1" }, resumed.Traces.Select(trace => trace.CallId).ToArray());
    }

    [TestMethod]
    public async Task CheckpointedModeKeepsMultiplePendingResolutionsInCallOrderAndRecordsRejectTrace()
    {
        var write = new Tool("write", approval: true);
        var runner = AgentRunnerFactory.CreateBounded(new Model(
            Calls(Call("write-1", "write"), Call("write-2", "write")),
            new AgentModelResponse([new TextBlock("done")])));
        var options = new AgentRunOptions(MaxConcurrency: 1, ApprovalMode: ApprovalBatchMode.Checkpointed);

        var paused = await runner.RunAsync(new AgentRunRequest([], [write], options));

        var afterSecond = await runner.ResolveAsync(paused.Checkpoint!, [write], "write-2", ApprovalDecision.Reject, options);
        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, afterSecond.Outcome);
        Assert.AreEqual("write-1", afterSecond.PendingCalls.Single().Id);
        Assert.AreEqual(ToolOutcome.Rejected, afterSecond.Checkpoint!.CurrentBatch.Single(item => item.Call.Id == "write-2").Result!.Outcome);
        Assert.AreEqual(ToolOutcome.Rejected, afterSecond.Traces.Single().Outcome);

        var resumed = await runner.ResolveAsync(afterSecond.Checkpoint, [write], "write-1", ApprovalDecision.Execute, options);

        Assert.AreEqual(AgentRunOutcome.Completed, resumed.Outcome);
        CollectionAssert.AreEqual(new[] { "write-1", "write-2" }, resumed.Results.Select(result => result.CallId).ToArray());
        CollectionAssert.AreEqual(new[] { "write-1", "write-2" }, resumed.Transcript.Single(message => message.Role == TranscriptRole.Tool).ToolResults.Select(result => result.CallId).ToArray());
        CollectionAssert.AreEqual(new[] { "write-1", "write-2" }, resumed.Traces.Select(trace => trace.CallId).ToArray());
        CollectionAssert.AreEqual(new[] { ToolOutcome.Succeeded, ToolOutcome.Rejected }, resumed.Traces.Select(trace => trace.Outcome).ToArray());
        Assert.AreEqual(1, write.CallCount);
    }

    [TestMethod]
    public async Task CheckpointedModeRejectsPendingCallWithoutExecutingIt()
    {
        var write = new Tool("write", approval: true);
        var runner = AgentRunnerFactory.CreateBounded(new Model(Calls(Call("write-1", "write")), new AgentModelResponse([new TextBlock("done")])));
        var paused = await runner.RunAsync(new AgentRunRequest([], [write], new AgentRunOptions(ApprovalMode: ApprovalBatchMode.Checkpointed)));

        var resumed = await runner.ResolveAsync(paused.Checkpoint!, [write], "write-1", ApprovalDecision.Reject);

        Assert.AreEqual(AgentRunOutcome.Completed, resumed.Outcome);
        Assert.AreEqual(0, write.CallCount);
        var toolMessage = resumed.Transcript.Single(message => message.Role == TranscriptRole.Tool);
        Assert.IsTrue(toolMessage.IsMeta);
        Assert.AreEqual(ToolOutcome.Rejected, toolMessage.ToolResults.Single().Outcome);
        Assert.AreEqual(ToolOutcome.Rejected, resumed.Traces.Single().Outcome);
    }

    [TestMethod]
    public async Task CheckpointedModeContinuesEventStreamMonotonicallyAcrossResolve()
    {
        var read = new Tool("read");
        var write = new Tool("write", approval: true);
        var events = new List<AgentRunEvent>();
        var model = new Model(
            new AgentModelResponse([new TextBlock("Step 1"), new ToolCallBlock(Call("r1", "read")), new ToolCallBlock(Call("w1", "write"))], AgentFinishReason.ToolCalls),
            new AgentModelResponse([new TextBlock("All done")]));
        var options = new AgentRunOptions(
            MaxConcurrency: 1,
            ApprovalMode: ApprovalBatchMode.Checkpointed,
            Observer: (e, _) =>
            {
                events.Add(e);
                return ValueTask.CompletedTask;
            });
        var runner = AgentRunnerFactory.CreateBounded(model);

        var paused = await runner.RunAsync(new AgentRunRequest([], [read, write], options));
        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, paused.Outcome);
        Assert.AreEqual(events[^1].Sequence, paused.Checkpoint!.LastEventSequence);

        var resumed = await runner.ResolveAsync(paused.Checkpoint, [read, write], "w1", ApprovalDecision.Execute, options);
        Assert.AreEqual(AgentRunOutcome.Completed, resumed.Outcome);

        CollectionAssert.AreEqual(
            Enumerable.Range(1, events.Count).Select(i => (long)i).ToArray(),
            events.Select(e => e.Sequence).ToArray());
        CollectionAssert.AreEqual(
            new[]
            {
                AgentRunEventKind.AssistantContent,
                AgentRunEventKind.ToolCallProposed,
                AgentRunEventKind.ToolCallProposed,
                AgentRunEventKind.ToolExecutionStarted,
                AgentRunEventKind.ToolExecutionCompleted,
                AgentRunEventKind.ToolExecutionCompleted,
                AgentRunEventKind.RunCompleted,
                AgentRunEventKind.ToolExecutionStarted,
                AgentRunEventKind.ToolExecutionCompleted,
                AgentRunEventKind.AssistantContent,
                AgentRunEventKind.RunCompleted
            },
            events.Select(e => e.Kind).ToArray());
        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, events[6].RunOutcome);
        Assert.AreEqual(AgentRunOutcome.Completed, events[^1].RunOutcome);
    }

    [TestMethod]
    public async Task CheckpointedModePreservesDynamicApproverOnResume()
    {
        var tool = new Tool("dynamic");
        var approverCalls = 0;
        var model = new Model(
            Calls(Call("c1", "dynamic")),
            Calls(Call("c2", "dynamic")),
            new AgentModelResponse([new TextBlock("finished")]));
        var options = new AgentRunOptions(
            ApprovalMode: ApprovalBatchMode.Checkpointed,
            Approver: (_, _) =>
            {
                approverCalls++;
                return ValueTask.FromResult(ApprovalDecision.Defer);
            });
        var runner = AgentRunnerFactory.CreateBounded(model);

        var firstPause = await runner.RunAsync(new AgentRunRequest([], [tool], options));
        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, firstPause.Outcome);
        Assert.AreEqual(1, approverCalls);

        var secondPause = await runner.ResolveAsync(firstPause.Checkpoint!, [tool], "c1", ApprovalDecision.Execute, options);
        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, secondPause.Outcome);
        Assert.AreEqual(2, approverCalls);
        Assert.AreEqual("c2", secondPause.PendingCalls.Single().Id);

        var completed = await runner.ResolveAsync(secondPause.Checkpoint!, [tool], "c2", ApprovalDecision.Execute, options);
        Assert.AreEqual(AgentRunOutcome.Completed, completed.Outcome);
        Assert.AreEqual(2, tool.CallCount);
    }

    [TestMethod]
    public async Task CheckpointedModePreservesHistoricalTracesWhenCallIdReusedAcrossTurns()
    {
        var read = new Tool("read");
        var write = new Tool("write", approval: true);
        var model = new Model(
            Calls(Call("shared-r", "read"), Call("shared-w", "write")),
            Calls(Call("shared-r", "read"), Call("shared-w", "write")),
            new AgentModelResponse([new TextBlock("done")]));
        var options = new AgentRunOptions(MaxConcurrency: 1, ApprovalMode: ApprovalBatchMode.Checkpointed);
        var runner = AgentRunnerFactory.CreateBounded(model);

        var firstPause = await runner.RunAsync(new AgentRunRequest([], [read, write], options));
        var secondPause = await runner.ResolveAsync(firstPause.Checkpoint!, [read, write], "shared-w", ApprovalDecision.Execute, options);
        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, secondPause.Outcome);
        Assert.AreEqual(2, secondPause.Checkpoint!.PriorResults.Count);
        Assert.AreEqual(2, secondPause.Checkpoint.PriorTraces.Count);

        var completed = await runner.ResolveAsync(secondPause.Checkpoint, [read, write], "shared-w", ApprovalDecision.Reject, options);
        Assert.AreEqual(AgentRunOutcome.Completed, completed.Outcome);
        Assert.AreEqual(4, completed.Results.Count);
        Assert.AreEqual(4, completed.Traces.Count);
        CollectionAssert.AreEqual(
            new[] { ToolOutcome.Succeeded, ToolOutcome.Succeeded, ToolOutcome.Succeeded, ToolOutcome.Rejected },
            completed.Traces.Select(t => t.Outcome).ToArray());
    }

    [TestMethod]
    public async Task CheckpointedModeSupportsBatchResolveInSingleCall()
    {
        var write = new Tool("write", approval: true);
        var model = new Model(
            Calls(Call("w1", "write"), Call("w2", "write")),
            new AgentModelResponse([new TextBlock("batch-done")]));
        var options = new AgentRunOptions(ApprovalMode: ApprovalBatchMode.Checkpointed);
        var runner = AgentRunnerFactory.CreateBounded(model);

        var paused = await runner.RunAsync(new AgentRunRequest([], [write], options));
        Assert.AreEqual(2, paused.PendingCalls.Count);

        var resumed = await runner.ResolveAsync(
            paused.Checkpoint!,
            [write],
            new Dictionary<string, ApprovalDecision>(StringComparer.Ordinal)
            {
                ["w2"] = ApprovalDecision.Reject,
                ["w1"] = ApprovalDecision.Execute
            },
            options);

        Assert.AreEqual(AgentRunOutcome.Completed, resumed.Outcome);
        Assert.AreEqual("batch-done", resumed.FinalText);
        CollectionAssert.AreEqual(new[] { "w1", "w2" }, resumed.Results.Select(r => r.CallId).ToArray());
        CollectionAssert.AreEqual(new[] { ToolOutcome.Succeeded, ToolOutcome.Rejected }, resumed.Results.Select(r => r.Outcome).ToArray());
        CollectionAssert.AreEqual(new[] { ToolOutcome.Succeeded, ToolOutcome.Rejected }, resumed.Traces.Select(t => t.Outcome).ToArray());
    }

    [TestMethod]
    public async Task CheckpointedModeSupportsConcurrentReadsBeforeDeferringWrite()
    {
        var bothStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var entered = new CountdownEvent(2);
        var readA = new BarrierTool("read_a", bothStarted, entered);
        var readB = new BarrierTool("read_b", bothStarted, entered);
        var write = new Tool("write", approval: true);
        var runner = AgentRunnerFactory.CreateBounded(new Model(Calls(
            Call("r1", "read_a"),
            Call("r2", "read_b"),
            Call("w1", "write"))));

        var paused = await runner.RunAsync(new AgentRunRequest(
            [],
            [readA, readB, write],
            new AgentRunOptions(MaxConcurrency: 2, ApprovalMode: ApprovalBatchMode.Checkpointed)));

        Assert.AreEqual(AgentRunOutcome.ApprovalDeferred, paused.Outcome);
        Assert.AreEqual(2, paused.Results.Count);
        Assert.AreEqual("w1", paused.PendingCalls.Single().Id);
    }

    [TestMethod]
    public async Task CheckpointedModeSuppliesToolExecutionContextInRunAndResolve()
    {
        var read = new ContextTool("read");
        var write = new ContextTool("write", requiresApproval: true);
        var model = new Model(
            Calls(Call("r1", "read"), Call("w1", "write")),
            new AgentModelResponse([new TextBlock("done")]));
        var runner = AgentRunnerFactory.CreateBounded(model);
        var options = new AgentRunOptions(MaxConcurrency: 1, ApprovalMode: ApprovalBatchMode.Checkpointed);

        var paused = await runner.RunAsync(new AgentRunRequest([], [read, write], options));
        Assert.IsNotNull(read.Context);
        Assert.AreEqual("r1", read.Context.ToolCallId);
        Assert.AreEqual(1, read.Context.Iteration);
        Assert.IsNull(write.Context);

        var resumed = await runner.ResolveAsync(paused.Checkpoint!, [read, write], "w1", ApprovalDecision.Execute, options);
        Assert.AreEqual(AgentRunOutcome.Completed, resumed.Outcome);
        Assert.IsNotNull(write.Context);
        Assert.AreEqual("w1", write.Context.ToolCallId);
        Assert.AreEqual(1, write.Context.Iteration);
    }

    [TestMethod]
    public async Task ResolveAsyncRejectsInvalidDecisionsAndDoubleResolution()
    {
        var read = new Tool("read");
        var write = new Tool("write", approval: true);
        var runner = AgentRunnerFactory.CreateBounded(new Model(Calls(Call("r1", "read"), Call("w1", "write"))));
        var paused = await runner.RunAsync(new AgentRunRequest([], [read, write], new AgentRunOptions(ApprovalMode: ApprovalBatchMode.Checkpointed)));
        var checkpoint = paused.Checkpoint!;

        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await runner.ResolveAsync(checkpoint, [read, write], "w1", ApprovalDecision.Defer));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await runner.ResolveAsync(checkpoint, [read, write], "missing", ApprovalDecision.Execute));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await runner.ResolveAsync(checkpoint, [read, write], new Dictionary<string, ApprovalDecision>()));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await runner.ResolveAsync(checkpoint, [read, write], "r1", ApprovalDecision.Execute));
    }
}
