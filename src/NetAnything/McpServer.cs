using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace NetAnything;

/// <summary>
/// The tool's commands as Model Context Protocol tools on standard input and output, for agents that call tools
/// instead of running a shell. Every tool runs the same code as the command of the same name.
/// </summary>
public static class McpServer
{
    public static async Task<int> RunAsync()
    {
        // An empty builder: nothing in the folder the server is started from (an appsettings.json of the app under
        // test, for example) is read, and nothing is logged to standard output, which belongs to the protocol.
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddMcpServer().WithStdioServerTransport().WithTools<Tools>();
        await builder.Build().RunAsync();
        return 0;
    }

    [McpServerToolType]
    public sealed class Tools
    {
        private const string DirectoryHelp = "Root of the git repository that holds .netanything/. Defaults to the folder the server was started in.";
        private const string BaseHelp = "The base branch the recording is committed on, when it is not the remote default, main or master.";

        [McpServerTool(Name = "doctor"), Description("Checks what record and gate need (git, the SDK, the config, a free port, database variables, an untouched recording) and says which part is missing. Does not start the app. Run it first, and whenever another tool fails for a reason that is not about the app.")]
        public static Task<CallToolResult> Doctor(
            [Description(DirectoryHelp)] string? directory = null,
            [Description(BaseHelp)] string? baseBranch = null) =>
            RunAsync(directory, ["doctor", .. Base(baseBranch)]);

        [McpServerTool(Name = "record"), Description("Records how the ORIGINAL app behaves: starts it, replays .netanything/requests.json and stores the scrubbed answers. Only for code that has not been changed yet; the gate refuses a recording made on changed code. Needs a clean working tree.")]
        public static Task<CallToolResult> Record(
            [Description(DirectoryHelp)] string? directory = null,
            [Description("Only for an app with stand-ins that was recorded before: answer its calls from the answers already in .netanything/outgoing.json instead of asking the real services again. A call without a stored answer fails the recording.")] bool keepAnswers = false) =>
            RunAsync(directory, ["record", .. keepAnswers ? new[] { "--keep-answers" } : []]);

        [McpServerTool(Name = "gate"), Description("Starts the changed app, replays the recorded requests and compares every answer with the recording. The work is done only when this passes. On failure the text lists each differing step with '-' lines from the recording and '+' lines from now: fix the app, never the recording.")]
        public static Task<CallToolResult> Gate(
            [Description(DirectoryHelp)] string? directory = null,
            [Description(BaseHelp)] string? baseBranch = null,
            [Description("Only while a port is done route by route: also pass when the new app answers some steps with 404 because their routes are not ported yet. A result of PASS WITH UNPORTED STEPS is not a finished result: the work is not done until the gate passes without this.")] bool allowUnported = false) =>
            RunAsync(directory, ["gate", .. Base(baseBranch), .. allowUnported ? new[] { "--allow-unported" } : []]);

        [McpServerTool(Name = "probe"), Description("Measures how much the recording checks: plants small changes in a throwaway copy of the last commit and reports which ones the gate notices ('Caught N of M', with a MISSED line per change nobody checks). Takes minutes. Run it after the gate passes and report its result.")]
        public static Task<CallToolResult> Probe(
            [Description(DirectoryHelp)] string? directory = null,
            [Description("How many changes to try; each one starts the app once. Default 20.")] int? max = null,
            [Description("Only plant changes under this folder, for a repository with several projects.")] string? folder = null) =>
            RunAsync(directory, ["probe", .. max is null ? [] : new[] { "--max", max.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) }, .. folder is null ? [] : new[] { "--in", folder }]);

        [McpServerTool(Name = "coverage"), Description("Lists what the steps in .netanything/requests.json never reach: the routes of an HTTP app, read from its source without starting it, or the public members of a library (the calls are made once). Run it while writing the steps, before record. It only informs.")]
        public static Task<CallToolResult> Coverage(
            [Description(DirectoryHelp)] string? directory = null,
            [Description("Only read routes from the source under this folder, for a repository with several projects.")] string? folder = null) =>
            RunAsync(directory, ["coverage", .. folder is null ? [] : new[] { "--in", folder }]);

        private static string[] Base(string? baseBranch) => baseBranch is null ? [] : ["--base", baseBranch];

        private static async Task<CallToolResult> RunAsync(string? directory, string[] args)
        {
            var output = new StringWriter();
            var exitCode = await Cli.RunAsync(args, output, Path.GetFullPath(directory ?? Environment.CurrentDirectory));
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = output.ToString() }],
                // A failed gate is the tool working, but the agent must not read it as success.
                IsError = exitCode != 0,
            };
        }
    }
}
