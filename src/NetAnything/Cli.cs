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
                case "gate" when args.Length == 1:
                    return await Commands.GateAsync(workspace, output, appEnvironment, baseBranch: null);
                case "gate" when args.Length == 3 && args[1] == "--base":
                    return await Commands.GateAsync(workspace, output, appEnvironment, baseBranch: args[2]);
                case "selftest" when args.Length == 1:
                    return await Selftest.RunAsync(output);
                default:
                    output.WriteLine("Usage: net-anything record | gate [--base <branch>] | selftest");
                    return 2;
            }
        }
        catch (Exception error)
        {
            // Anything that stops a check from running is a failure, never a skip.
            output.WriteLine(error is ToolException ? $"FAIL: {error.Message}" : $"FAIL: {error.GetType().Name}: {error.Message}");
            return 1;
        }
    }
}
