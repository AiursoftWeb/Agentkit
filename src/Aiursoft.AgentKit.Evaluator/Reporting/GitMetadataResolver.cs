using System.Diagnostics;
using System.Reflection;

namespace Aiursoft.AgentKit.Evaluator.Reporting;

/// <summary>
/// Resolves repository commit, branch, and dirty status for tagging evaluation runs and reports.
/// Falls back from live git CLI inspection to assembly informational version metadata and CI environment variables.
/// </summary>
public static class GitMetadataResolver
{
    public static GitMetadata? Resolve(Assembly? hostAssembly = null, string? workingDirectory = null)
    {
        var commit = RunGit(workingDirectory, "rev-parse", "HEAD");
        if (IsHexCommit(commit))
        {
            var branch = RunGit(workingDirectory, "symbolic-ref", "--short", "HEAD");
            var status = RunGit(workingDirectory, "status", "--porcelain");
            return new GitMetadata(
                commit!,
                string.IsNullOrWhiteSpace(branch) ? null : branch,
                status is not null ? status.Length > 0 : null);
        }

        var assemblyCommit = (hostAssembly is not null ? ReadAssemblyCommit(hostAssembly) : null)
            ?? (Assembly.GetEntryAssembly() is { } entry ? ReadAssemblyCommit(entry) : null);
        if (IsHexCommit(assemblyCommit))
        {
            return new GitMetadata(assemblyCommit!);
        }

        var envCommit = (Environment.GetEnvironmentVariable("CI_COMMIT_SHA")
            ?? Environment.GetEnvironmentVariable("GITHUB_SHA"))?.Trim();
        return IsHexCommit(envCommit) ? new GitMetadata(envCommit!) : null;
    }

    public static string? ReadAssemblyCommit(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var plus = version.IndexOf('+');
        if (plus < 0 || plus + 1 >= version.Length)
        {
            return null;
        }

        var suffix = version[(plus + 1)..].Trim();
        var dot = suffix.IndexOf('.');
        return dot > 0 ? suffix[..dot] : suffix;
    }

    public static string? FormatDirectorySuffix(GitMetadata? git)
    {
        if (git is null || !IsHexCommit(git.Commit))
        {
            return null;
        }

        var shortSha = git.Commit.Length > 7
            ? git.Commit[..7].ToLowerInvariant()
            : git.Commit.ToLowerInvariant();
        return git.Dirty == true ? $"{shortSha}-dirty" : shortSha;
    }

    internal static bool IsHexCommit(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length is < 7 or > 40)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static string? RunGit(string? workingDirectory, params string[] args)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "git",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (!string.IsNullOrWhiteSpace(workingDirectory))
            {
                startInfo.WorkingDirectory = workingDirectory;
            }
            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(2000))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }

            return process.ExitCode == 0 ? output.Trim() : null;
        }
        catch
        {
            return null;
        }
    }
}
