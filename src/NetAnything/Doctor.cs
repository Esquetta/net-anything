using System.Text.RegularExpressions;

namespace NetAnything;

/// <summary>
/// Checks what record and gate need before they can run, and says which part is missing.
/// It does not start the app and does not contact a database or another service.
/// </summary>
public static partial class Doctor
{
    public static int Run(Workspace workspace, TextWriter output, IReadOnlyDictionary<string, string>? appEnvironment, string? baseBranch)
    {
        var failures = 0;

        void Report(string name, Func<string?> check, string notUsed = "not used")
        {
            try
            {
                var detail = check();
                output.WriteLine(detail is null ? $"--    {name}: {notUsed}" : $"ok    {name}: {detail}");
            }
            catch (Exception problem)
            {
                // One broken part must not hide the state of the others.
                failures++;
                output.WriteLine(problem is ToolException ? $"FAIL  {name}: {problem.Message}" : $"FAIL  {name}: {problem.GetType().Name}: {problem.Message}");
            }
        }

        Report("git", () =>
        {
            RecordingLock.RequireRepoRoot(workspace.RepoDirectory);
            return "found, and this is the repository root";
        });
        Report("dotnet", () => Version(workspace.RepoDirectory) ?? throw new ToolException("the .NET SDK was not found, or the one this repository asks for is not installed."));

        Config? config = null;
        Report("config", () =>
        {
            var loaded = workspace.Config;
            // A library is called, not started: it has a build command and an assembly instead.
            var run = loaded.Start ?? loaded.Build;
            if (run?.Command is null)
            {
                throw new ToolException($"{Workspace.FolderName}/config.json needs a start command.");
            }

            string[] texts = [run.Command, loaded.BaseUrl ?? "", .. run.Args ?? []];
            string[] filled = [.. texts, loaded.Build?.Command ?? "", .. loaded.Build?.Args ?? [], loaded.Assembly ?? "", loaded.AssemblyAfter ?? "", .. loaded.Files ?? []];
            // A window title is a regular expression and may hold <...> of its own; a draft's placeholder is all of the value.
            if (filled.Any(text => Placeholder().IsMatch(text)) || WholePlaceholder().IsMatch(loaded.ReadyWindow ?? ""))
            {
                throw new ToolException($"{Workspace.FolderName}/config.json still has a placeholder in angle brackets. Fill it in.");
            }

            var known = (loaded.StandIns ?? []).Select(standIn => standIn.Name).ToHashSet();
            var unknown = texts.Concat((run.Environment ?? []).Values)
                .SelectMany(text => StandInReference().Matches(text)).Select(match => match.Groups[1].Value).FirstOrDefault(name => !known.Contains(name));
            if (unknown is not null)
            {
                throw new ToolException($"{{standIn:{unknown}}} is used but no stand-in of that name is listed.");
            }

            loaded.Compare?.Validate();
            config = loaded;
            // The arguments are not printed: they can hold a connection string or a key.
            return loaded.Start is null
                ? $"builds with '{run.Command}' and calls {loaded.Assembly}"
                : $"starts '{loaded.Start.Command}' with {(loaded.Start.Args ?? []).Length} arguments";
        });
        Report("requests", () =>
        {
            var count = workspace.Requests.Length;
            // What init drafts for a step it cannot know: a value that is nothing but <...>.
            return QuotedPlaceholder().IsMatch(File.ReadAllText(Path.Combine(workspace.RepoDirectory, Workspace.FolderName, "requests.json")))
                ? throw new ToolException($"{Workspace.FolderName}/requests.json still has a placeholder in angle brackets. Fill it in.")
                : $"{count} steps";
        });

        if (config is not null)
        {
            // A console program, or a worker without a web endpoint, listens on nothing.
            Report("address", () => config.BaseUrl is null ? null : AppRun.IsAddressFree(config)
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

            RecordingLock.Verify(workspace, baseBranch);
            return $"{workspace.Recording.Steps.Length} steps, untouched since it was made";
        }, notUsed: "none yet");

        if (!workspace.Exists("recording.json"))
        {
            output.WriteLine("Next: run 'net-anything record' on the original code, then commit .netanything/ by itself on the base branch.");
        }

        return failures == 0 ? 0 : 1;
    }

    private static string? Version(string repoDirectory)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("dotnet", "--version")
            {
                // In the repository, so that a global.json asking for a missing SDK is noticed.
                WorkingDirectory = repoDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            process.StandardInput.Close();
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

    [GeneratedRegex(@"^<[^<>]+>$")]
    private static partial Regex WholePlaceholder();

    [GeneratedRegex(@"""<[^<>""]+>""")]
    private static partial Regex QuotedPlaceholder();

    [GeneratedRegex(@"\{standIn:([^}]+)\}")]
    private static partial Regex StandInReference();
}
