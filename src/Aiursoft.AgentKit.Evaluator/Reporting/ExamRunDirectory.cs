using System.Globalization;

namespace Aiursoft.AgentKit.Evaluator.Reporting;

/// <summary>
/// Helpers for atomically reserving timestamped, git-tagged evaluation run directories
/// and safely resolving child paths contained within a root directory.
/// </summary>
public static class ExamRunDirectory
{
    public static string Reserve(
        string outputRoot,
        DateTimeOffset startedAt,
        GitMetadata? gitMetadata = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputRoot);
        var fullRoot = Path.GetFullPath(outputRoot);
        Directory.CreateDirectory(fullRoot);

        var stamp = startedAt.UtcDateTime.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture);
        var gitSuffix = GitMetadataResolver.FormatDirectorySuffix(gitMetadata);
        var baseName = gitSuffix is not null ? $"{stamp}-{gitSuffix}" : stamp;

        var temporary = ResolveContainedPath(fullRoot, $".run-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporary);
        try
        {
            for (var suffix = 0; ; suffix++)
            {
                var directoryName = suffix == 0 ? baseName : $"{baseName}-{suffix:00}";
                var target = ResolveContainedPath(fullRoot, directoryName);
                try
                {
                    Directory.Move(temporary, target);
                    return target;
                }
                catch (IOException) when (Directory.Exists(target))
                {
                    // Another concurrent or historical run already owns this directory name.
                }
            }
        }
        finally
        {
            if (Directory.Exists(temporary))
            {
                Directory.Delete(temporary, recursive: true);
            }
        }
    }

    public static string ResolveContainedPath(string rootDirectory, params string[] segments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Length == 0)
            throw new ArgumentException("At least one relative path segment is required.", nameof(segments));

        var fullRoot = Path.GetFullPath(rootDirectory);
        var combined = fullRoot;
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment) || Path.IsPathRooted(segment))
                throw new InvalidOperationException($"Path segment '{segment}' must be a non-empty relative path.");
            combined = Path.Combine(combined, segment);
        }

        var fullTarget = Path.GetFullPath(combined);
        var relative = Path.GetRelativePath(fullRoot, fullTarget);
        if (Path.IsPathRooted(relative) ||
            string.Equals(relative, "..", StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Resolved path escapes the root directory.");
        }

        return fullTarget;
    }
}
