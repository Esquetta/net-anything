using NetAnything.Fixture;

namespace NetAnything;

public static class Cli
{
    /// <summary>Runs one command in <paramref name="directory"/> and returns the process exit code.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, string directory)
    {
        switch (args.FirstOrDefault())
        {
            case "fixture" when args.Length == 2:
                return await FixtureApp.RunAsync(args[1]);
            default:
                output.WriteLine("Usage: net-anything <record|gate|selftest>");
                return 2;
        }
    }
}
