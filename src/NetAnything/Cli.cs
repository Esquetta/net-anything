using NetAnything.Fixture;

namespace NetAnything;

public static class Cli
{
    /// <summary>
    /// Runs one command in <paramref name="directory"/> and returns the process exit code.
    /// <paramref name="appEnvironment"/> is added to the environment of the app the tool starts.
    /// </summary>
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        string directory,
        IReadOnlyDictionary<string, string>? appEnvironment = null)
    {
        var workspace = new Workspace(directory);
        try
        {
            switch (args.FirstOrDefault())
            {
                case "fixture" when args.Length == 2:
                    return await FixtureApp.RunAsync(args[1]);
                case "fixture-reset":
                    return FixtureApp.ResetDatabase(args);
                case "record" when args.Length == 1:
                    return await Commands.RecordAsync(workspace, output, appEnvironment);
                case "record" when args is [_, "--keep-answers"]:
                    return await Commands.RecordAsync(workspace, output, appEnvironment, keepAnswers: true);
                case "gate" when GateOptions(args) is var (gateBase, allowUnported):
                    return await Commands.GateAsync(workspace, output, appEnvironment, gateBase, allowUnported);
                case "probe" when ProbeOptions(args) is var (max, folder):
                    return await Probe.RunAsync(workspace, output, appEnvironment, max, folder);
                case "setup" when args.Length == 1:
                    return Setup.Run(workspace, output);
                case "init" when args.Length == 1:
                    return Init.Run(workspace, output, project: null);
                case "init" when args.Length == 3 && args[1] == "--project":
                    return Init.Run(workspace, output, args[2]);
                case "doctor" when args.Length == 1:
                    return Doctor.Run(workspace, output, appEnvironment, baseBranch: null);
                case "doctor" when args.Length == 3 && args[1] == "--base":
                    return Doctor.Run(workspace, output, appEnvironment, baseBranch: args[2]);
                case "mcp" when args.Length == 1:
                    return await McpServer.RunAsync();
                case "selftest" when args.Length == 1:
                    return await Selftest.RunAsync(output);
                case "coverage" when args.Length == 1:
                    return await Coverage.RunAsync(workspace, output, appEnvironment, folder: null);
                case "coverage" when args.Length == 3 && args[1] == "--in":
                    return await Coverage.RunAsync(workspace, output, appEnvironment, args[2]);
                case "calls" when args.Length == 1:
                    foreach (var line in await AppRun.DescribeLibraryAsync(workspace, appEnvironment))
                    {
                        output.WriteLine(line);
                    }

                    return 0;
                default:
                    output.WriteLine("Usage: net-anything setup | init [--project <path>] | doctor [--base <branch>] | record [--keep-answers] | gate [--base <branch>] [--allow-unported] | probe [--max <n>] [--in <folder>] | coverage [--in <folder>] | calls | selftest | mcp");
                    return 2;
            }
        }
        catch (Exception error)
        {
            // Anything that stops a check from running is a failure, never a skip.
            output.WriteLine(error is ToolException ? $"FAIL: {error.Message}" : $"FAIL: {error.GetType().Name}: {error.Message}");
            if (error is ToolException { AppOutput.Count: > 0 } failure)
            {
                output.WriteLine("Last output of the app (its first error lines, then its last lines):");
                foreach (var line in failure.AppOutput)
                {
                    output.WriteLine("  | " + line);
                }
            }
            return 1;
        }
    }

    // probe [--max <n>] [--in <folder>]; null when the arguments are not understood.
    private static (int Max, string? Folder)? ProbeOptions(string[] args)
    {
        var max = 20;
        string? folder = null;
        for (var index = 1; index < args.Length; index += 2)
        {
            if (index + 1 >= args.Length)
            {
                return null;
            }

            if (args[index] == "--max" && int.TryParse(args[index + 1], out var parsed) && parsed > 0)
            {
                max = parsed;
            }
            else if (args[index] == "--in")
            {
                folder = args[index + 1];
            }
            else
            {
                return null;
            }
        }

        return (max, folder);
    }

    // gate [--base <branch>] [--allow-unported]; null when the arguments are not understood.
    private static (string? Base, bool AllowUnported)? GateOptions(string[] args)
    {
        string? baseBranch = null;
        var allowUnported = false;
        for (var index = 1; index < args.Length; index++)
        {
            if (args[index] == "--allow-unported")
            {
                allowUnported = true;
            }
            else if (args[index] == "--base" && index + 1 < args.Length)
            {
                baseBranch = args[++index];
            }
            else
            {
                return null;
            }
        }

        return (baseBranch, allowUnported);
    }
}
