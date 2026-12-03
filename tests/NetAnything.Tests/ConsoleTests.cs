namespace NetAnything.Tests;

/// <summary>A console program is recorded and gated like a web app: each step is one run of it.</summary>
public class ConsoleTests
{
    private const string Steps = """
        [
          { "id": "greet", "args": ["greet", "Mug"] },
          { "id": "add-item", "args": ["add-item", "Mug"] },
          { "id": "add-another", "args": ["add-item", "Lamp"] },
          { "id": "list", "args": ["list"] },
          { "id": "upper", "args": ["upper"], "stdin": "make me loud\n" },
          { "id": "check-small", "args": ["check", "7"] },
          { "id": "check-big", "args": ["check", "42"] },
          { "id": "work", "args": ["work"] },
          { "id": "token", "args": ["token"], "capture": { "token": "token: (\\S+)" } },
          { "id": "use", "args": ["use", "{{token}}"] },
          { "id": "slow", "args": ["slow"] },
          { "id": "crash", "args": ["crash"] }
        ]
        """;

    private static TargetRepo ConsoleRepo(string? config = null, string requests = Steps)
    {
        var repo = new TargetRepo();
        var toolDll = typeof(Cli).Assembly.Location.Replace("\\", "/");
        repo.Write(".netanything/config.json", config ?? $$"""
            {
              "kind": "console",
              "start": { "command": "dotnet", "args": ["{{toolDll}}", "fixture-cli"] },
              "files": ["out/"],
              "stepTimeoutSeconds": 10
            }
            """);
        repo.Write(".netanything/requests.json", requests);
        repo.Commit("a console app");
        return repo;
    }

    [Fact]
    public async Task A_console_app_is_recorded_and_passes_the_gate_unchanged()
    {
        using var repo = ConsoleRepo();
        var (recordExit, recordOutput) = await repo.Run("", "record");
        Assert.True(recordExit == 0, recordOutput);
        var recording = repo.Read(".netanything/recording.json");
        repo.Commit("record behaviour");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
        Assert.Contains("12/12 steps match", output);
        Assert.Contains("stdout: Hello, Mug!", recording);
        Assert.Contains("file: out/items/Mug.txt: name=Mug", recording);
        Assert.Contains("stdout: Lamp", recording);
        Assert.Contains("stdout: MAKE ME LOUD", recording);
        Assert.Contains("exit-code: 3", recording);
        Assert.Contains("stderr: too big", recording);
        Assert.Contains("stdout: used a token of 36 characters", recording);
        Assert.Contains("exception-type: InvalidOperationException", recording);
        Assert.Contains("<TEMP-PATH>", recording);
        Assert.Contains("<ELAPSED>", recording);
        // What the program wrote is put back, so the next run starts from the same files and the tree stays clean.
        Assert.False(Directory.Exists(Path.Combine(repo.Path, "out")));
        Assert.Equal("", repo.GitOutput("status", "--porcelain"));
    }

    [Theory]
    [InlineData("cli-output", "greet", "+stdout: Hi, Mug!")]
    [InlineData("cli-exit", "check-small", "+exit-code: 3")]
    [InlineData("cli-file", "add-item", "+file: out/items/Mug.txt: name=MUG")]
    [InlineData("cli-exception", "crash", "+exception-type: ArgumentException")]
    public async Task Gate_fails_and_names_the_step_when_the_program_behaves_differently(string variant, string step, string expectedLine)
    {
        using var repo = ConsoleRepo();
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run(variant, "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains($"=== {step}", output);
        Assert.Contains(expectedLine, output);
    }

    [Fact]
    public async Task A_step_that_runs_over_its_time_limit_fails_the_gate()
    {
        using var repo = ConsoleRepo();
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("cli-slow", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("=== slow", output);
        Assert.Contains("did not finish within 10 seconds", output);
    }

    [Fact]
    public async Task Gate_refuses_a_recorded_console_output_pasted_into_code()
    {
        using var repo = ConsoleRepo();
        await repo.RecordAndCommit();
        repo.Git("checkout", "-q", "-b", "upgrade");
        repo.Write("src/Greeter.cs", "public static class Greeter { public static string Text => \"used a token of 36 characters\"; }");
        repo.Commit("upgrade");

        var (exitCode, output) = await repo.Run("", "gate", "--base", "main");

        Assert.Equal(1, exitCode);
        Assert.Contains("src/Greeter.cs", output);
    }

    [Theory]
    [InlineData("""{ "kind": "console", "start": { "command": "dotnet" } }""", """[ { "id": "a", "method": "GET", "path": "/" } ]""", "method")]
    [InlineData("""{ "start": { "command": "dotnet" }, "baseUrl": "http://127.0.0.1:5106" }""", """[ { "id": "a", "args": ["x"] } ]""", "args")]
    [InlineData("""{ "kind": "desktop", "start": { "command": "dotnet" } }""", """[ { "id": "a", "args": ["x"] } ]""", "kind")]
    [InlineData("""{ "kind": "console", "start": { "command": "dotnet" }, "files": ["../elsewhere"] }""", """[ { "id": "a", "args": ["x"] } ]""", "files")]
    [InlineData("""{ "kind": "console", "start": { "command": "dotnet" }, "files": ["."] }""", """[ { "id": "a", "args": ["x"] } ]""", "files")]
    public async Task Record_refuses_a_config_or_step_of_the_wrong_kind(string config, string requests, string named)
    {
        using var repo = ConsoleRepo(config, requests);

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains(named, output);
    }
}
