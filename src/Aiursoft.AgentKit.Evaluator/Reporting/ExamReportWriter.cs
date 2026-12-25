namespace Aiursoft.AgentKit.Evaluator.Reporting;

/// <summary>Writes JSON and HTML evaluation reports to disk using <see cref="ExamReportRenderer"/>.</summary>
public static class ExamReportWriter
{
    public static async Task WriteAsync(
        RepetitionReport report,
        string directory,
        ExamHtmlRenderOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        var fullDirectory = Path.GetFullPath(directory);
        Directory.CreateDirectory(fullDirectory);

        var jsonPath = ExamRunDirectory.ResolveContainedPath(fullDirectory, "report.json");
        var htmlPath = ExamRunDirectory.ResolveContainedPath(fullDirectory, "report.html");

        await File.WriteAllTextAsync(jsonPath, ExamReportRenderer.SerializeJson(report), cancellationToken);
        await File.WriteAllTextAsync(htmlPath, ExamReportRenderer.RenderHtml(report, options), cancellationToken);
    }

    public static async Task WriteSummaryAsync(
        SummaryReport report,
        string directory,
        ExamHtmlRenderOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        var fullDirectory = Path.GetFullPath(directory);
        Directory.CreateDirectory(fullDirectory);

        var jsonPath = ExamRunDirectory.ResolveContainedPath(fullDirectory, "summary.json");
        var htmlPath = ExamRunDirectory.ResolveContainedPath(fullDirectory, "summary.html");

        await File.WriteAllTextAsync(jsonPath, ExamReportRenderer.SerializeJson(report), cancellationToken);
        await File.WriteAllTextAsync(htmlPath, ExamReportRenderer.RenderSummaryHtml(report, options), cancellationToken);
    }
}
