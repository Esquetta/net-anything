using System.Text.RegularExpressions;

namespace NetAnything;

/// <summary>
/// Checks what record and gate need before they can run, and says which part is missing.
/// It does not start the app and does not contact a database or another service.
/// </summary>
public static partial class Doctor
{
    public static int Run(Workspace workspace, TextWriter output, IReadOnlyDictionary<string, string>? appEnvironment)
    {
        var failures = 0;

        void Report(string name, Func<string?> check)
        {
            try
            {
                var detail = check();
                output.WriteLine(detail is null ? $"--    {name}: not used" : $"ok    {name}: {detail}");
            }
            catch (ToolException problem)
            {
                failures++;
                output.WriteLine($"FAIL  {name}: {problem.Message}");
            }
        }

        Report("git", () =>
        {
            RecordingLock.RequireRepoRoot(workspace.RepoDirectory);
            return "repository root";
        });
        Report("dotnet", () => Version("dotnet", "--version") ?? throw new ToolException("the .NET SDK was not found."));

        Config? config = null;
        Report("config", () =>
        {
            var loaded = workspace.Config;
            string[] texts = [loaded.Start.Command, loaded.BaseUrl, .. loaded.Start.Args ?? []];
            if (texts.Any(text => Placeholder().IsMatch(text)))
            {
                throw new ToolException($"{Workspace.FolderName}/config.json still has a placeholder in angle brackets. Fill it in.");
            }

            var known = (loaded.StandIns ?? []).Select(standIn => standIn.Name).ToHashSet();
            var unknown = texts.Concat((loaded.Start.Environment ?? []).Values)
                .SelectMany(text => StandInReference().Matches(text)).Select(match => match.Groups[1].Value).FirstOrDefault(name => !known.Contains(name));
            if (unknown is not null)
            {
                throw new ToolException($"{{standIn:{unknown}}} is used but no stand-in of that name is listed.");
            }

            config = loaded;
            return $"starts with '{loaded.Start.Command} {string.Join(' ', loaded.Start.Args ?? [])}'";
        });
        Report("requests", () => $"{workspace.Requests.Length} steps");

        if (config is not null)
        {
            Report("address", () => AppRun.IsAddressFree(config)
                ? $"{config.BaseUrl} is free"
                : throw new ToolException($"something is already answering on {config.BaseUrl}. Stop it; the tool starts the app itself."));
            Report("database", () =>
            {
                // Only checks that the variables are there; their values are never printed.
                var databases = new Databases(config, appEnvironment, workspace.RepoDirectory);
                if (!databases.Any)
                {
                    return null;
                }

                return config.ResetDatabase is null
                    ? throw new ToolException("databases are listed but there is no resetDatabase command.")
                    : $"{config.Databases!.Length} configured, connection string variables are set";
            });
        }

        Report("source", () => SourceChecks.HiddenSources(workspace.RepoDirectory) is { Count: > 0 } hidden
            ? throw new ToolException(string.Join(" ", hidden))
            : "no C# file is hidden from git");
        Report("recording", () =>
        {
            if (!workspace.Exists("recording.json"))
            {
                return null;
            }

            RecordingLock.Verify(workspace, baseBranch: null);
            return $"{workspace.Recording.Steps.Length} steps, untouched since it was made";
        });

        if (!workspace.Exists("recording.json") && failures == 0)
        {
            output.WriteLine("Next: run 'net-anything record' on the original code, then commit .netanything/ by itself on the base branch.");
        }

        return failures == 0 ? 0 : 1;
    }

    private static string? Version(string command, string argument)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(command, argument)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            var version = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode == 0 ? version : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    [GeneratedRegex(@"<[^<>]+>")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\{standIn:([^}]+)\}")]
    private static partial Regex StandInReference();
}
