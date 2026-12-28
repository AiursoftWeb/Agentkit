using Aiursoft.AgentKit.Evaluator.Reporting;
using Aiursoft.AgentKit.Messages;
using Newtonsoft.Json.Linq;

namespace Aiursoft.AgentKit.Evaluator.Tests;

[TestClass]
public sealed class ExamReportingTests
{
    [TestMethod]
    public void ClassifyFailureKindPrefersStructuredOutcomeAndFallsBackToErrorText()
    {
        var validCase = new EvaluationCaseResult("ok", 1, true, true, []);
        Assert.IsNull(ExamReportBuilder.ClassifyFailureKind(validCase));

        var structuredStep = new EvaluationStepEvidence(
            0,
            null,
            null,
            [],
            new JObject(),
            string.Empty,
            8,
            TimeSpan.FromSeconds(1),
            Valid: false,
            Error: "custom error without outcome token",
            Outcome: AgentRunOutcome.MaxIterations);
        var structuredCase = new EvaluationCaseResult("max-iter", 1, false, false, [], "custom error", [structuredStep]);
        Assert.AreEqual("MaxIterations", ExamReportBuilder.ClassifyFailureKind(structuredCase));

        var lengthStep = structuredStep with { Outcome = AgentRunOutcome.Length };
        Assert.AreEqual(
            "LengthLimit",
            ExamReportBuilder.ClassifyFailureKind(new EvaluationCaseResult("len", 1, false, false, [], "err", [lengthStep])));

        var timeoutFallback = new EvaluationCaseResult("timeout", 1, false, false, [], "Timeout or cancellation");
        Assert.AreEqual("Timeout", ExamReportBuilder.ClassifyFailureKind(timeoutFallback));

        var execFallback = new EvaluationCaseResult("exec", 1, false, false, [], "ExecutionFailure");
        Assert.AreEqual("ExecutionFailure", ExamReportBuilder.ClassifyFailureKind(execFallback));

        var legacyModelFallback = new EvaluationCaseResult(
            "legacy",
            1,
            false,
            false,
            [],
            "Agent run ended with outcome 'ModelFailure' (ClientException).");
        Assert.AreEqual("ModelFailure", ExamReportBuilder.ClassifyFailureKind(legacyModelFallback));
    }

    [TestMethod]
    public void BuildScenarioReportHonorsIncludeTraceAndAggregatesUsage()
    {
        var step = new EvaluationStepEvidence(
            0,
            "user-1",
            "board-1",
            [
                new EvaluationToolTrace(
                    "search_docs",
                    JToken.Parse("{\"Query\":\"install\"}"),
                    JToken.Parse("{\"HitCount\":2}"),
                    1,
                    TimeSpan.FromMilliseconds(150),
                    "call-1",
                    ToolOutcome.Succeeded)
            ],
            JToken.Parse("{\"Status\":\"Completed\",\"DocumentCount\":5}"),
            "Use apt install.",
            2,
            TimeSpan.FromMilliseconds(450),
            Valid: true,
            Error: null,
            Thinking: ["Check docs first"],
            Usage: new AgentTokenUsage(120, 40, CacheReadTokens: 20, ReasoningTokens: 10),
            Outcome: AgentRunOutcome.Completed);

        var caseResult = new EvaluationCaseResult(
            "install-guide",
            1,
            Passed: false,
            Valid: true,
            [
                new EvaluationAssertionResult("cite", "grounding", false, 0, 10, true, false, "Missing citation")
            ],
            Error: null,
            Steps: [step]);

        var withTrace = ExamReportBuilder.BuildScenarioReport(
            caseResult,
            TimeSpan.FromSeconds(1.2),
            includeTrace: true,
            name: "Install Guide",
            stepContextProvider: _ => new ExamStepContext(
                "How do I install?",
                new Dictionary<string, string> { ["currentDocumentPath"] = "docs/install.md" }));

        Assert.AreEqual("Install Guide", withTrace.Name);
        Assert.IsNotNull(withTrace.Steps);
        Assert.AreEqual(1, withTrace.Steps.Count);
        Assert.AreEqual("How do I install?", withTrace.Steps[0].Input);
        Assert.AreEqual("docs/install.md", withTrace.Steps[0].Metadata!["currentDocumentPath"]);
        Assert.AreEqual("Check docs first", withTrace.Steps[0].Thinking!.Single());
        Assert.AreEqual("Missing citation", withTrace.Assertions[0].Detail);
        Assert.IsNotNull(withTrace.Usage);
        Assert.AreEqual(160, withTrace.Usage.TotalTokens);
        Assert.AreEqual(10, withTrace.Usage.ReasoningTokens);

        var withoutTrace = ExamReportBuilder.BuildScenarioReport(
            caseResult,
            TimeSpan.FromSeconds(1.2),
            includeTrace: false);

        Assert.IsNull(withoutTrace.Steps);
        Assert.IsNull(withoutTrace.Error);
        Assert.IsNull(withoutTrace.Assertions[0].Detail);
        Assert.IsNotNull(withoutTrace.Usage);
        Assert.AreEqual(160, withoutTrace.Usage.TotalTokens);
    }

    [TestMethod]
    public void SummarizeCandidateAndBuildSummaryReportComputeStatistics()
    {
        var weights = new Dictionary<string, double> { ["grounding"] = 0.6, ["safety"] = 0.4 };
        var passCase = new EvaluationCaseResult("c1", 1, true, true,
            [
                new EvaluationAssertionResult("a1", "grounding", true, 10, 10, true, false, ""),
                new EvaluationAssertionResult("a2", "safety", true, 10, 10, true, false, "")
            ]);
        var partialCase = new EvaluationCaseResult("c1", 1, false, true,
            [
                new EvaluationAssertionResult("a1", "grounding", false, 0, 10, true, false, "miss"),
                new EvaluationAssertionResult("a2", "safety", true, 10, 10, true, false, "")
            ]);

        var score1 = EvaluationScoreCalculator.Calculate([passCase], weights);
        var score2 = EvaluationScoreCalculator.Calculate([partialCase], weights);

        var run1 = ExamReportBuilder.BuildRepetitionReport(
            "cand-a",
            "model-x",
            1,
            score1,
            [ExamReportBuilder.BuildScenarioReport(passCase, TimeSpan.FromSeconds(1), includeTrace: false)],
            strategyId: "production",
            promptHash: ExamReportBuilder.ComputeSha256Hash("prompt-v1"),
            enabledTools: ["search", "read"]);
        var run2 = ExamReportBuilder.BuildRepetitionReport(
            "cand-a",
            "model-x",
            2,
            score2,
            [ExamReportBuilder.BuildScenarioReport(partialCase, TimeSpan.FromSeconds(2), includeTrace: false)],
            strategyId: "production",
            promptHash: ExamReportBuilder.ComputeSha256Hash("prompt-v1"),
            enabledTools: ["search", "read"]);

        var summary = ExamReportBuilder.SummarizeCandidate(
            "cand-a",
            "model-x",
            [run1, run2],
            strategyId: "production",
            promptHash: run1.PromptHash,
            enabledTools: run1.EnabledTools);

        Assert.AreEqual(2, summary.Repetitions);
        Assert.AreEqual(70d, summary.Mean, 0.001);
        Assert.AreEqual(40d, summary.Minimum, 0.001);
        Assert.AreEqual(100d, summary.Maximum, 0.001);
        Assert.AreEqual(30d, summary.StandardDeviation, 0.001);
        Assert.AreEqual(1d, summary.CompletionRate, 0.001);
        Assert.AreEqual(0, summary.IncompleteRuns);
        Assert.AreEqual(0, summary.InvalidScenarios);
        Assert.AreEqual(2, summary.Dimensions.Count);
        Assert.AreEqual("grounding", summary.Dimensions[0].Dimension);
        Assert.AreEqual(50d, summary.Dimensions[0].MeanScore, 0.001);
        Assert.AreEqual("safety", summary.Dimensions[1].Dimension);
        Assert.AreEqual(100d, summary.Dimensions[1].MeanScore, 0.001);

        var passingReport = ExamReportBuilder.BuildSummaryReport(
            new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero),
            failBelow: 70,
            [summary],
            scenarioHash: ExamReportBuilder.ComputeSha256Hash(new[] { "c1" }),
            git: new GitMetadata("a447762abcdef", "master", false));
        Assert.IsTrue(passingReport.Passed);

        var failingReport = ExamReportBuilder.BuildSummaryReport(
            new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero),
            failBelow: 75,
            [summary]);
        Assert.IsFalse(failingReport.Passed);
    }

    [TestMethod]
    public void RendererSerializesCamelCaseJsonWithoutNullsAndPreservesStateKeys()
    {
        var step = new StepReport(
            0,
            "Question",
            [new ToolTraceReport("search", JToken.Parse("{\"QueryText\":\"abc\"}"), JToken.Parse("{\"TotalHits\":1}"), 1, 0.25)],
            JToken.Parse("{\"CustomPascalKey\":\"kept\"}"),
            "Answer",
            1,
            0.5,
            Valid: true,
            Metadata: new Dictionary<string, string> { ["CurrentDocumentPath"] = "intro.md" });

        var report = new RepetitionReport(
            "1.0",
            "cand-1",
            "model-1",
            1,
            100,
            Incomplete: false,
            [new DimensionReport("grounding", 100, 1, 100)],
            [new ScenarioReport("s1", true, true, 100, 0.5, null, [new AssertionReport("a1", "grounding", true, 10, 10)], Steps: [step])],
            ScenarioHash: "abcdef1234567890",
            Git: new GitMetadata("a4477621234567", "master", true));

        var json = ExamReportRenderer.SerializeJson(report);
        var parsed = JObject.Parse(json);

        Assert.AreEqual("1.0", parsed["schemaVersion"]?.ToObject<string>());
        Assert.AreEqual("cand-1", parsed["candidateId"]?.ToObject<string>());
        Assert.IsNull(parsed["strategyId"]);
        Assert.IsNull(parsed["scenarios"]![0]!["steps"]![0]!["thinking"]);
        Assert.AreEqual("kept", parsed["scenarios"]![0]!["steps"]![0]!["state"]!["CustomPascalKey"]?.ToObject<string>());
        Assert.AreEqual("intro.md", parsed["scenarios"]![0]!["steps"]![0]!["metadata"]!["CurrentDocumentPath"]?.ToObject<string>());
        Assert.AreEqual("abc", parsed["scenarios"]![0]!["steps"]![0]!["tools"]![0]!["parameters"]!["QueryText"]?.ToObject<string>());
    }

    [TestMethod]
    public void RendererGeneratesDiagnosticHtmlWithTracesThinkingAndEscaping()
    {
        var xss = "<script>alert('xss')</script>";
        var passingScenario = new ScenarioReport(
            "pass-1",
            Valid: true,
            Passed: true,
            Score: 100,
            ElapsedSeconds: 0.4,
            FailureKind: null,
            Assertions: [new AssertionReport("ok-1", "grounding", true, 10, 10)],
            Steps:
            [
                new StepReport(
                    0,
                    "Safe question",
                    [],
                    JToken.Parse("{\"ok\":true}"),
                    "Safe answer",
                    1,
                    0.4,
                    Valid: true)
            ]);

        var failingScenario = new ScenarioReport(
            "fail-1",
            Valid: false,
            Passed: false,
            Score: 0,
            ElapsedSeconds: 1.5,
            FailureKind: "ModelFailure",
            Assertions: [new AssertionReport("bad-1", "safety", false, 0, 10, true, true, $"Detail {xss}")],
            Error: $"Failure {xss}",
            Steps:
            [
                new StepReport(
                    0,
                    $"Ask {xss}",
                    [
                        new ToolTraceReport(
                            "read_doc",
                            JToken.Parse("{\"path\":\"<tag>\"}"),
                            JToken.Parse("{\"ok\":false}"),
                            1,
                            0.2,
                            "call-9",
                            "Failed",
                            $"ToolErr {xss}")
                    ],
                    JToken.Parse("{\"state\":\"<bad>\"}"),
                    $"Resp {xss}",
                    2,
                    1.5,
                    Valid: false,
                    SubjectId: "user-a",
                    ContextId: "doc-b",
                    Error: $"StepErr {xss}",
                    Thinking: [$"Think {xss}"],
                    Usage: new TokenUsageReport(50, 20, 70, ReasoningTokens: 8),
                    Metadata: new Dictionary<string, string> { ["currentDocumentPath"] = "a/<b.md>" })
            ],
            Usage: new TokenUsageReport(50, 20, 70, ReasoningTokens: 8));

        var report = new RepetitionReport(
            "1.0",
            "cand-1",
            "model-1",
            1,
            50,
            Incomplete: true,
            [new DimensionReport("grounding", 100, 0.5, 50)],
            [passingScenario, failingScenario],
            ScenarioHash: "0123456789abcdef0123456789abcdef",
            Git: new GitMetadata("a4477629999999", "main", true),
            Usage: new TokenUsageReport(50, 20, 70, ReasoningTokens: 8));

        var html = ExamReportRenderer.RenderHtml(report, new ExamHtmlRenderOptions("DocsViewer Exam"));

        StringAssert.Contains(html, "<title>DocsViewer Exam Run</title>");
        StringAssert.Contains(html, "<h2>Execution Traces</h2>");
        StringAssert.Contains(html, "<details><summary class=\"pass\"><strong>pass-1</strong>");
        StringAssert.Contains(html, "<details open><summary class=\"fail\"><strong>fail-1</strong>");
        StringAssert.Contains(html, "Thinking (1 block(s))");
        StringAssert.Contains(html, "reasoning:8");
        StringAssert.Contains(html, "a447762-dirty");
        StringAssert.Contains(html, "(main)");
        Assert.IsFalse(html.Contains("<script>", StringComparison.OrdinalIgnoreCase), "Raw script tag must never appear in HTML output.");
        StringAssert.Contains(html, "&lt;script&gt;");

        var summaryHtml = ExamReportRenderer.RenderSummaryHtml(
            new SummaryReport(
                "1.0",
                new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero),
                70,
                Passed: false,
                [
                    new CandidateSummary(
                        "cand-1",
                        "model-1",
                        1,
                        50,
                        50,
                        50,
                        0,
                        0,
                        1,
                        1,
                        [new DimensionSummary("grounding", 100, 50)],
                        StrategyId: "production",
                        PromptHash: "fedcba9876543210",
                        EnabledTools: ["search", "read"])
                ],
                ScenarioHash: "0123456789abcdef0123456789abcdef",
                Git: new GitMetadata("a4477629999999", "main", true)),
            new ExamHtmlRenderOptions("DocsViewer Exam"));

        StringAssert.Contains(summaryHtml, "<title>DocsViewer Exam Summary</title>");
        StringAssert.Contains(summaryHtml, "<th>Strategy</th><th>Tools</th><th>Prompt hash</th>");
        StringAssert.Contains(summaryHtml, "a447762-dirty");
    }

    [TestMethod]
    public async Task WriterPersistsJsonAndHtmlAndDirectoryHelpersPreventTraversal()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agentkit-eval-report-{Guid.NewGuid():N}");
        try
        {
            var startedAt = new DateTimeOffset(2026, 12, 25, 9, 30, 0, TimeSpan.Zero);
            var git = new GitMetadata("A4477621234567890", "master", Dirty: true);

            var runDir1 = ExamRunDirectory.Reserve(tempRoot, startedAt, git);
            var runDir2 = ExamRunDirectory.Reserve(tempRoot, startedAt, git);

            Assert.AreEqual("2026-12-25-093000-a447762-dirty", Path.GetFileName(runDir1));
            Assert.AreEqual("2026-12-25-093000-a447762-dirty-01", Path.GetFileName(runDir2));

            var repDir = ExamRunDirectory.ResolveContainedPath(runDir1, "cand-1", "repetition-1");
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                ExamRunDirectory.ResolveContainedPath(runDir1, "..", "escape"));
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                ExamRunDirectory.ResolveContainedPath(runDir1, Path.GetTempPath()));

            var rep = new RepetitionReport("1.0", "cand-1", "m", 1, 100, false, [], [], Git: git);
            var summary = new SummaryReport("1.0", startedAt, 70, true, [], Git: git);

            await ExamReportWriter.WriteAsync(rep, repDir);
            await ExamReportWriter.WriteSummaryAsync(summary, runDir1);

            Assert.IsTrue(File.Exists(Path.Combine(repDir, "report.json")));
            Assert.IsTrue(File.Exists(Path.Combine(repDir, "report.html")));
            Assert.IsTrue(File.Exists(Path.Combine(runDir1, "summary.json")));
            Assert.IsTrue(File.Exists(Path.Combine(runDir1, "summary.html")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [TestMethod]
    public void GitMetadataResolverFormatsSuffixAndResolvesRepository()
    {
        Assert.AreEqual("a447762", GitMetadataResolver.FormatDirectorySuffix(new GitMetadata("A447762999")));
        Assert.AreEqual("a447762-dirty", GitMetadataResolver.FormatDirectorySuffix(new GitMetadata("A447762999", Dirty: true)));
        Assert.IsNull(GitMetadataResolver.FormatDirectorySuffix(new GitMetadata("not-a-sha")));
        Assert.IsNull(GitMetadataResolver.FormatDirectorySuffix(null));

        var resolved = GitMetadataResolver.Resolve(typeof(ExamReportingTests).Assembly);
        Assert.IsNotNull(resolved);
        Assert.IsTrue(resolved.Commit.Length >= 7);
    }
}
