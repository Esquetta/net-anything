using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NetAnything.Tests;

/// <summary>The same commands, offered to a coding agent over the Model Context Protocol on standard input and output.</summary>
public class McpTests
{
    /// <summary>A client that speaks the protocol by hand: one JSON message per line, as any MCP client does over stdio.</summary>
    private sealed class Client : IDisposable
    {
        private readonly Process _server;
        private int _nextId;

        public Client(string directory)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = directory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            start.ArgumentList.Add(typeof(Cli).Assembly.Location);
            start.ArgumentList.Add("mcp");
            _server = Process.Start(start)!;
            _server.ErrorDataReceived += (_, _) => { };
            _server.BeginErrorReadLine();
            Call("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" },
            });
            Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
        }

        public JsonNode Call(string method, JsonObject? parameters = null)
        {
            var id = ++_nextId;
            Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() });
            while (true)
            {
                var read = _server.StandardOutput.ReadLineAsync();
                Assert.True(read.Wait(TimeSpan.FromMinutes(3)), $"no answer to {method}");
                var line = read.Result ?? throw new InvalidOperationException($"the server closed its output before answering {method}");
                // Everything on standard output must be protocol; a stray line of text would break a real client.
                var message = JsonNode.Parse(line)!;
                if (message["id"]?.GetValue<int>() == id)
                {
                    Assert.True(message["error"] is null, line);
                    return message["result"]!;
                }
            }
        }

        public (string Text, bool IsError) Tool(string name, JsonObject arguments)
        {
            var result = Call("tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments });
            return (string.Concat(result["content"]!.AsArray().Select(block => block!["text"]?.GetValue<string>())), result["isError"]?.GetValue<bool>() ?? false);
        }

        public void Dispose()
        {
            _server.StandardInput.Close();
            if (!_server.WaitForExit(5000))
            {
                _server.Kill(entireProcessTree: true);
            }

            _server.Dispose();
        }

        private void Send(JsonObject message)
        {
            _server.StandardInput.WriteLine(message.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
            _server.StandardInput.Flush();
        }
    }

    [Fact]
    public async Task The_server_offers_the_commands_an_agent_needs_and_says_what_each_is_for()
    {
        using var repo = new TargetRepo();
        await Task.CompletedTask;
        using var client = new Client(repo.Path);

        var tools = client.Call("tools/list")["tools"]!.AsArray();

        Assert.Equal(["coverage", "doctor", "gate", "probe", "record"], tools.Select(tool => tool!["name"]!.GetValue<string>()).Order());
        Assert.All(tools, tool => Assert.False(string.IsNullOrWhiteSpace(tool!["description"]?.GetValue<string>())));
    }

    [Fact]
    public async Task A_gate_run_through_the_server_passes_and_fails_as_the_command_does()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();
        using var client = new Client(repo.Path);

        var passing = client.Tool("gate", new JsonObject { ["directory"] = repo.Path });
        repo.Write(".netanything/recording.json", repo.Read(".netanything/recording.json").Replace("status: 400", "status: 404"));
        var refused = client.Tool("gate", new JsonObject { ["directory"] = repo.Path });

        Assert.Contains("PASS", passing.Text);
        Assert.False(passing.IsError);
        Assert.Contains("was changed after recording", refused.Text);
        Assert.True(refused.IsError);
    }

    [Fact]
    public async Task Record_through_the_server_passes_on_the_request_to_keep_the_answers()
    {
        // An app without stand-ins: the option is refused before anything is started, which shows it arrived.
        using var repo = new TargetRepo();
        await Task.CompletedTask;
        using var client = new Client(repo.Path);

        var (text, isError) = client.Tool("record", new JsonObject { ["directory"] = repo.Path, ["keepAnswers"] = true });

        Assert.Contains("--keep-answers is for an app with standIns", text);
        Assert.True(isError);
        Assert.False(File.Exists(Path.Combine(repo.Path, ".netanything", "recording.json")));
    }

    [Fact]
    public async Task Doctor_through_the_server_reports_on_the_folder_it_is_given()
    {
        using var repo = new TargetRepo();
        await Task.CompletedTask;
        using var client = new Client(Path.GetTempPath());

        var (text, isError) = client.Tool("doctor", new JsonObject { ["directory"] = repo.Path });

        Assert.Contains("ok    requests: 8 steps", text);
        Assert.False(isError);
    }
}
