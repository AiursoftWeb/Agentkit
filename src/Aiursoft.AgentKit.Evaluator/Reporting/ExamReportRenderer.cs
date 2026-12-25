using System.Globalization;
using System.Net;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace Aiursoft.AgentKit.Evaluator.Reporting;

public sealed record ExamHtmlRenderOptions(string TitlePrefix = "Exam");

/// <summary>
/// Pure in-memory JSON and HTML renderer for evaluation reports. Performs strict HTML encoding
/// and never reads or writes files or environment variables.
/// </summary>
public static class ExamReportRenderer
{
    public static JsonSerializerSettings CreateJsonSettings() => new()
    {
        ContractResolver = new DefaultContractResolver
        {
            NamingStrategy = new CamelCaseNamingStrategy
            {
                ProcessDictionaryKeys = false,
                OverrideSpecifiedNames = false
            }
        },
        NullValueHandling = NullValueHandling.Ignore,
        Formatting = Formatting.Indented
    };

    private static readonly JsonSerializerSettings JsonSettings = CreateJsonSettings();

    public static string SerializeJson(RepetitionReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return JsonConvert.SerializeObject(report, JsonSettings);
    }

    public static string SerializeJson(SummaryReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return JsonConvert.SerializeObject(report, JsonSettings);
    }

    public static string RenderHtml(RepetitionReport report, ExamHtmlRenderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        var titlePrefix = string.IsNullOrWhiteSpace(options?.TitlePrefix) ? "Exam" : options.TitlePrefix.Trim();
        var title = $"{titlePrefix} Run";
        var html = new StringBuilder(HtmlStart(title));

        html.Append("<h1>").Append(Encode(title)).Append("</h1><p>Schema: <code>").Append(Encode(report.SchemaVersion))
            .Append("</code> · Incomplete: ").Append(report.Incomplete)
            .Append(" · Candidate: ").Append(Encode(report.CandidateId))
            .Append(" · Model: <code>").Append(Encode(report.Model)).Append("</code>")
            .Append(" · Repetition: ").Append(report.Repetition)
            .Append(" · Score: <strong>").Append(Number(report.Total)).Append("</strong>");
        if (report.StartedAt is { } startedAt)
        {
            html.Append(" · Started (UTC): ").Append(Encode(startedAt.ToString("O", CultureInfo.InvariantCulture)));
        }
        if (!string.IsNullOrWhiteSpace(report.StrategyId))
        {
            html.Append(" · Strategy: <code>").Append(Encode(report.StrategyId)).Append("</code>");
        }
        if (!string.IsNullOrWhiteSpace(report.ScenarioHash))
        {
            html.Append(" · Scenario hash: <code title=\"").Append(Encode(report.ScenarioHash)).Append("\">")
                .Append(Encode(ShortHash(report.ScenarioHash))).Append("</code>");
        }
        if (!string.IsNullOrWhiteSpace(report.PromptHash))
        {
            html.Append(" · Prompt hash: <code title=\"").Append(Encode(report.PromptHash)).Append("\">")
                .Append(Encode(ShortHash(report.PromptHash))).Append("</code>");
        }
        AppendGitHtml(html, report.Git);
        if (report.Usage is not null)
        {
            html.Append(" · Tokens: ").Append(Encode(FormatUsage(report.Usage)));
        }
        html.Append("</p>");

        if (report.EnabledTools is { Count: > 0 })
        {
            html.Append("<p>Enabled tools (").Append(report.EnabledTools.Count).Append("): <code>")
                .Append(Encode(string.Join(", ", report.EnabledTools))).Append("</code></p>");
        }
        AppendMetadataParagraph(html, report.Metadata);

        var showScenarioName = report.Scenarios.Any(s => !string.IsNullOrWhiteSpace(s.Name));
        html.Append("<h2>Scenarios</h2><table><tr><th>ID</th>");
        if (showScenarioName) html.Append("<th>Name</th>");
        html.Append("<th>Valid</th><th>Passed</th><th>Score</th><th>Elapsed (s)</th><th>Failure</th><th>Error</th></tr>");
        foreach (var scenario in report.Scenarios)
        {
            var cssClass = scenario.Passed ? "pass" : "fail";
            html.Append("<tr class=\"").Append(cssClass).Append("\"><td><code>").Append(Encode(scenario.Id)).Append("</code></td>");
            if (showScenarioName)
            {
                html.Append("<td>").Append(Encode(scenario.Name)).Append("</td>");
            }
            html.Append("<td>").Append(scenario.Valid)
                .Append("</td><td>").Append(scenario.Passed)
                .Append("</td><td>").Append(Number(scenario.Score))
                .Append("</td><td>").Append(Number(scenario.ElapsedSeconds))
                .Append("</td><td>").Append(Encode(scenario.FailureKind))
                .Append("</td><td>").Append(Encode(scenario.Error)).Append("</td></tr>");
        }
        html.Append("</table>");

        html.Append("<h2>Dimensions</h2><table><tr><th>Dimension</th><th>Score</th><th>Weight</th><th>Contribution</th></tr>");
        foreach (var dimension in report.Dimensions)
        {
            html.Append("<tr><td>").Append(Encode(dimension.Dimension))
                .Append("</td><td>").Append(Number(dimension.Score))
                .Append("</td><td>").Append(Number(dimension.Weight))
                .Append("</td><td>").Append(Number(dimension.Contribution)).Append("</td></tr>");
        }
        html.Append("</table>");

        html.Append("<h2>Assertions</h2><table><tr><th>Scenario</th><th>ID</th><th>Dimension</th><th>Matched</th><th>Earned / Max</th><th>Required</th><th>HardFail</th><th>Detail</th></tr>");
        foreach (var scenario in report.Scenarios)
        {
            foreach (var assertion in scenario.Assertions)
            {
                html.Append("<tr class=\"").Append(assertion.Matched ? "pass" : "fail").Append("\"><td><code>")
                    .Append(Encode(scenario.Id)).Append("</code></td><td><code>")
                    .Append(Encode(assertion.Id)).Append("</code></td><td>")
                    .Append(Encode(assertion.Dimension)).Append("</td><td>")
                    .Append(assertion.Matched).Append("</td><td>")
                    .Append(Number(assertion.Earned)).Append(" / ").Append(Number(assertion.Maximum)).Append("</td><td>")
                    .Append(assertion.Required).Append("</td><td>")
                    .Append(assertion.HardFail).Append("</td><td>")
                    .Append(Encode(assertion.Detail)).Append("</td></tr>");
            }
        }
        html.Append("</table>");

        if (report.Scenarios.Any(scenario => scenario.Steps is { Count: > 0 }))
        {
            html.Append("<h2>Execution Traces</h2>");
            foreach (var scenario in report.Scenarios)
            {
                if (scenario.Steps is not { Count: > 0 }) continue;
                var openAttr = scenario.Passed ? string.Empty : " open";
                html.Append("<details").Append(openAttr).Append("><summary class=\"")
                    .Append(scenario.Passed ? "pass" : "fail").Append("\"><strong>")
                    .Append(Encode(scenario.Id)).Append("</strong>");
                if (!string.IsNullOrWhiteSpace(scenario.Name))
                {
                    html.Append(" (").Append(Encode(scenario.Name)).Append(')');
                }
                html.Append(" — ").Append(scenario.Passed ? "PASS" : scenario.Valid ? "FAIL" : "INVALID")
                    .Append(" (").Append(Number(scenario.Score)).Append("/100, ")
                    .Append(Number(scenario.ElapsedSeconds)).Append('s');
                if (scenario.Usage is not null)
                {
                    html.Append(", ").Append(Encode(FormatUsage(scenario.Usage)));
                }
                html.Append(")</summary>");
                AppendMetadataParagraph(html, scenario.Metadata);

                foreach (var step in scenario.Steps)
                {
                    html.Append("<div class=\"step\"><h3>Step ").Append(step.StepIndex)
                        .Append(" — ").Append(step.Valid ? "Valid" : "Invalid")
                        .Append(" (iterations: ").Append(step.IterationCount)
                        .Append(", tools: ").Append(step.Tools.Count)
                        .Append(", elapsed: ").Append(Number(step.ElapsedSeconds)).Append('s');
                    if (step.Usage is not null)
                    {
                        html.Append(", ").Append(Encode(FormatUsage(step.Usage)));
                    }
                    html.Append(")</h3>");

                    if (!string.IsNullOrWhiteSpace(step.Input))
                    {
                        html.Append("<p><strong>Input:</strong> ").Append(Encode(step.Input)).Append("</p>");
                    }
                    if (!string.IsNullOrWhiteSpace(step.SubjectId) || !string.IsNullOrWhiteSpace(step.ContextId))
                    {
                        html.Append("<p>");
                        if (!string.IsNullOrWhiteSpace(step.SubjectId))
                        {
                            html.Append("<strong>Subject:</strong> <code>").Append(Encode(step.SubjectId)).Append("</code>");
                        }
                        if (!string.IsNullOrWhiteSpace(step.SubjectId) && !string.IsNullOrWhiteSpace(step.ContextId))
                        {
                            html.Append(" · ");
                        }
                        if (!string.IsNullOrWhiteSpace(step.ContextId))
                        {
                            html.Append("<strong>Context:</strong> <code>").Append(Encode(step.ContextId)).Append("</code>");
                        }
                        html.Append("</p>");
                    }
                    AppendMetadataParagraph(html, step.Metadata);
                    if (!string.IsNullOrWhiteSpace(step.Error))
                    {
                        html.Append("<p class=\"fail\"><strong>Error:</strong> ").Append(Encode(step.Error)).Append("</p>");
                    }
                    if (step.Tools.Count > 0)
                    {
                        html.Append("<h4>Tool Calls</h4><ol>");
                        foreach (var tool in step.Tools)
                        {
                            html.Append("<li><strong>").Append(Encode(tool.Name)).Append("</strong>")
                                .Append(" (iter ").Append(tool.Iteration)
                                .Append(", ").Append(Number(tool.ElapsedSeconds)).Append('s');
                            if (!string.IsNullOrWhiteSpace(tool.Outcome))
                                html.Append(", ").Append(Encode(tool.Outcome));
                            if (!string.IsNullOrWhiteSpace(tool.CallId))
                                html.Append(", callId: <code>").Append(Encode(tool.CallId)).Append("</code>");
                            html.Append(')');
                            if (!string.IsNullOrWhiteSpace(tool.Error))
                            {
                                html.Append(" <span class=\"fail\">Error: ").Append(Encode(tool.Error)).Append("</span>");
                            }
                            html.Append("<details><summary>Parameters</summary><pre>")
                                .Append(Encode(FormatJson(tool.Parameters))).Append("</pre></details>")
                                .Append("<details><summary>Result</summary><pre>")
                                .Append(Encode(FormatJson(tool.Result))).Append("</pre></details></li>");
                        }
                        html.Append("</ol>");
                    }
                    if (step.Thinking is { Count: > 0 })
                    {
                        html.Append("<details><summary>Thinking (").Append(step.Thinking.Count).Append(" block(s))</summary>");
                        foreach (var block in step.Thinking)
                        {
                            html.Append("<pre>").Append(Encode(block)).Append("</pre>");
                        }
                        html.Append("</details>");
                    }
                    html.Append("<h4>Response</h4><pre>").Append(Encode(step.Response)).Append("</pre>");
                    html.Append("<details><summary>State Snapshot</summary><pre>")
                        .Append(Encode(FormatJson(step.State))).Append("</pre></details></div>");
                }
                html.Append("</details>");
            }
        }

        html.Append("</body></html>");
        return html.ToString();
    }

    public static string RenderSummaryHtml(SummaryReport report, ExamHtmlRenderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        var titlePrefix = string.IsNullOrWhiteSpace(options?.TitlePrefix) ? "Exam" : options.TitlePrefix.Trim();
        var title = $"{titlePrefix} Summary";
        var html = new StringBuilder(HtmlStart(title));

        html.Append("<h1>").Append(Encode(title)).Append("</h1><p>Schema: <code>").Append(Encode(report.SchemaVersion))
            .Append("</code> · Started (UTC): ")
            .Append(Encode(report.StartedAt.ToString("O", CultureInfo.InvariantCulture)))
            .Append(" · Pass threshold: ").Append(report.FailBelow.ToString(CultureInfo.InvariantCulture))
            .Append(" · Passed: <strong class=\"").Append(report.Passed ? "pass" : "fail").Append("\">")
            .Append(report.Passed).Append("</strong>");
        if (!string.IsNullOrWhiteSpace(report.ScenarioHash))
        {
            html.Append(" · Scenario hash: <code title=\"").Append(Encode(report.ScenarioHash)).Append("\">")
                .Append(Encode(ShortHash(report.ScenarioHash))).Append("</code>");
        }
        AppendGitHtml(html, report.Git);
        html.Append("</p>");
        AppendMetadataParagraph(html, report.Metadata);

        var showStrategy = report.Candidates.Any(c => !string.IsNullOrWhiteSpace(c.StrategyId));
        var showTools = report.Candidates.Any(c => c.EnabledTools is { Count: > 0 });
        var showPromptHash = report.Candidates.Any(c => !string.IsNullOrWhiteSpace(c.PromptHash));

        html.Append("<table><tr><th>Candidate</th><th>Model</th>");
        if (showStrategy) html.Append("<th>Strategy</th>");
        if (showTools) html.Append("<th>Tools</th>");
        if (showPromptHash) html.Append("<th>Prompt hash</th>");
        html.Append("<th>Runs</th><th>Mean</th><th>Min</th><th>Max</th><th>Stddev</th><th>Completion</th><th>Incomplete</th><th>Invalid scenarios</th></tr>");
        foreach (var candidate in report.Candidates)
        {
            html.Append("<tr><td><strong>").Append(Encode(candidate.Id)).Append("</strong></td><td><code>")
                .Append(Encode(candidate.Model)).Append("</code></td>");
            if (showStrategy)
            {
                html.Append("<td><code>").Append(Encode(candidate.StrategyId)).Append("</code></td>");
            }
            if (showTools)
            {
                html.Append("<td>").Append(candidate.EnabledTools?.Count ?? 0).Append("</td>");
            }
            if (showPromptHash)
            {
                html.Append("<td><code>").Append(Encode(ShortHash(candidate.PromptHash ?? string.Empty))).Append("</code></td>");
            }
            html.Append("<td>").Append(candidate.Repetitions)
                .Append("</td><td><strong>").Append(Number(candidate.Mean)).Append("</strong>")
                .Append("</td><td>").Append(Number(candidate.Minimum))
                .Append("</td><td>").Append(Number(candidate.Maximum))
                .Append("</td><td>").Append(Number(candidate.StandardDeviation))
                .Append("</td><td>").Append(Number(candidate.CompletionRate))
                .Append("</td><td>").Append(candidate.IncompleteRuns)
                .Append("</td><td>").Append(candidate.InvalidScenarios).Append("</td></tr>");
        }
        html.Append("</table>");

        html.Append("<h2>Dimension Averages</h2><table><tr><th>Candidate</th><th>Dimension</th><th>Mean score</th><th>Mean contribution</th></tr>");
        foreach (var candidate in report.Candidates)
        {
            foreach (var dimension in candidate.Dimensions)
            {
                html.Append("<tr><td>").Append(Encode(candidate.Id))
                    .Append("</td><td>").Append(Encode(dimension.Dimension))
                    .Append("</td><td>").Append(Number(dimension.MeanScore))
                    .Append("</td><td>").Append(Number(dimension.MeanContribution)).Append("</td></tr>");
            }
        }
        html.Append("</table></body></html>");
        return html.ToString();
    }

    private static void AppendMetadataParagraph(StringBuilder html, IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0) return;
        html.Append("<p>");
        var first = true;
        foreach (var (key, value) in metadata.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            if (!first) html.Append(" · ");
            first = false;
            html.Append("<strong>").Append(Encode(key)).Append(":</strong> <code>")
                .Append(Encode(value)).Append("</code>");
        }
        html.Append("</p>");
    }

    private static void AppendGitHtml(StringBuilder html, GitMetadata? git)
    {
        if (git is null || string.IsNullOrWhiteSpace(git.Commit)) return;
        var shortSha = git.Commit.Length > 7 ? git.Commit[..7] : git.Commit;
        var dirtySuffix = git.Dirty == true ? "-dirty" : string.Empty;
        var branchSuffix = string.IsNullOrWhiteSpace(git.Branch) ? string.Empty : $" ({git.Branch})";
        html.Append(" · Commit: <span title=\"").Append(Encode(git.Commit)).Append("\"><code>")
            .Append(Encode(shortSha + dirtySuffix)).Append("</code></span>")
            .Append(Encode(branchSuffix));
    }

    private static string FormatUsage(TokenUsageReport usage)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"in:{usage.InputTokens} / out:{usage.OutputTokens}");
        if (usage.ReasoningTokens is > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $" (reasoning:{usage.ReasoningTokens.Value})");
        }
        if (usage.CacheReadTokens is > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $" (cacheRead:{usage.CacheReadTokens.Value})");
        }
        return sb.ToString();
    }

    private static string ShortHash(string hash) => hash.Length > 12 ? hash[..12] : hash;

    private static string FormatJson(JToken? token) =>
        token is null || token.Type == JTokenType.Undefined
            ? "null"
            : token.ToString(Formatting.Indented);

    private static string HtmlStart(string title) =>
        "<!doctype html><html><head><meta charset=\"utf-8\"><title>" + Encode(title) +
        "</title><style>body{font-family:system-ui,-apple-system,sans-serif;max-width:1180px;margin:2rem auto;padding:0 1rem;line-height:1.5;color:#1f2937}" +
        "table{border-collapse:collapse;width:100%;margin-bottom:1.5rem}td,th{border:1px solid #d1d5db;padding:.5rem .75rem;text-align:left;vertical-align:top}" +
        "th{background:#f3f4f6}code{background:#f3f4f6;padding:.1rem .3rem;border-radius:3px}" +
        "details{border:1px solid #ddd;border-radius:4px;padding:.5rem .75rem;margin:.75rem 0}summary{cursor:pointer}" +
        "pre{background:#f6f8fa;padding:.75rem;overflow-x:auto;white-space:pre-wrap;word-break:break-word;border-radius:4px}" +
        ".step{border-top:1px solid #eee;margin-top:.75rem;padding-top:.5rem}.pass{color:#157347}.fail{color:#b02a37}</style></head><body>";

    private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    private static string Number(double value) => value.ToString("F2", CultureInfo.InvariantCulture);
}
