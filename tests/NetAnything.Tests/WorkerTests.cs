namespace NetAnything.Tests;

/// <summary>A worker runs through all steps; each step sets it going, and what it then did is the step's behaviour.</summary>
public class WorkerTests
{
    private static string ToolDll => typeof(Cli).Assembly.Location.Replace("\\", "/");

    private static string Drop(string id, string name, string extra = "") =>
        $$"""{ "id": "{{id}}", "run": { "command": "dotnet", "args": ["{{ToolDll}}", "fixture-cli", "drop", "{{name}}"] }{{extra}} }""";

    private static TargetRepo WorkerRepo(string? settings = null, string? steps = null)
    {
        var repo = new TargetRepo(withDatabase: true, withUpstream: true);
        repo.Write(".netanything/config.json", $$"""
            {
              "kind": "worker",
              "start": { "command": "dotnet", "args": ["{{ToolDll}}", "fixture-worker"], "environment": { "FIXTURE_UPSTREAM": "{standIn:rates}" } },
              "databases": [ { "name": "shop", "provider": "sqlite", "connectionStringVariable": "FIXTURE_DB" } ],
              "resetDatabase": { "command": "dotnet", "args": ["{{ToolDll}}", "fixture-reset", "{{repo.DatabaseFile!.Replace("\\", "/")}}"] },
              "standIns": [ { "name": "rates", "upstream": "{{repo.UpstreamUrl}}" } ],
              "files": ["inbox/", "outbox/"],
              "readyTimeoutSeconds": 30,
              "quietMilliseconds": 1000,
              "stepTimeoutSeconds": 15,
              {{settings ?? "\"compareLog\": \"^warn:\""}}
            }
            """);
        // Each step waits for the worker's own line: a quiet period alone is too short on a slow build server.
        repo.Write(".netanything/requests.json", steps ?? $$"""
            [
              {{Drop("drop-mug", "mug", ", \"waitForLog\": \"Processed mug\"")}},
              {{Drop("drop-bad", "bad", ", \"waitForLog\": \"Processed bad\"")}},
              {{Drop("drop-lamp", "lamp", ", \"waitForLog\": \"Processed lamp\"")}}
            ]
            """);
        repo.Commit("a worker");
        return repo;
    }

    [Fact]
    public async Task A_worker_is_recorded_and_passes_the_gate_unchanged()
    {
        using var repo = WorkerRepo();
        var (recordExit, recordOutput) = await repo.Run("", "record");
        Assert.True(recordExit == 0, recordOutput);
        var recording = repo.Read(".netanything/recording.json");
        repo.Commit("record behaviour");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
        Assert.Contains("3/3 steps match", output);
        // The starting data and the stop are not steps, for record as for the gate.
        Assert.Contains("Recorded 3 steps", recordOutput);
        Assert.Contains("database: shop.Items + Id=1, Name=mug, Price=1", recording);
        Assert.Contains("file: outbox/mug.done: processed mug", recording);
        Assert.Contains("outgoing: rates POST /notify", recording);
        Assert.Contains("log: warn: ", recording);
        Assert.Contains("Item bad has no price", recording);
        Assert.Contains("database: shop.Items + Id=3, Name=lamp, Price=1", recording);
        // Only the log lines the config asks for.
        Assert.DoesNotContain("Processed mug", recording);
        // What it did while stopping is a step of its own.
        Assert.Contains("\"(end)\"", recording);
        Assert.Contains("file: outbox/shutdown.txt: stopped cleanly", recording);
        Assert.False(Directory.Exists(Path.Combine(repo.Path, "outbox")));
        Assert.Equal("", repo.GitOutput("status", "--porcelain"));
    }

    [Fact]
    public async Task A_file_the_worker_keeps_open_for_writing_is_still_read()
    {
        using var repo = WorkerRepo();
        repo.Write(".netanything/config.json", repo.Read(".netanything/config.json").Replace("\"FIXTURE_UPSTREAM\":", "\"FIXTURE_JOURNAL\": \"1\", \"FIXTURE_UPSTREAM\":"));
        repo.Commit("a worker that keeps a journal open");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.True(exitCode == 0, output);
        var recording = repo.Read(".netanything/recording.json");
        Assert.Contains("file: outbox/journal.log: journal mug", recording);
        Assert.DoesNotContain("could not be read", recording);
        Assert.False(Directory.Exists(Path.Combine(repo.Path, "outbox")));
    }

    [Theory]
    [InlineData("worker-db", "drop-mug", "+database: shop.Items + Id=1, Name=mug, Price=2")]
    [InlineData("worker-file", "drop-mug", "+file: outbox/mug.done: handled mug")]
    [InlineData("worker-log", "drop-bad", "Item bad looks odd")]
    [InlineData("worker-stop", "(end)", "+file: outbox/shutdown.txt: stopped")]
    public async Task Gate_fails_and_names_the_step_when_the_worker_does_something_else(string variant, string step, string expectedLine)
    {
        using var repo = WorkerRepo();
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run(variant, "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains($"=== {step}", output);
        Assert.Contains(expectedLine, output);
    }

    [Fact]
    public async Task A_worker_that_never_reports_ready_is_not_recorded()
    {
        using var repo = WorkerRepo("\"readyLog\": \"Never logged\"");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("did not log 'Never logged'", output);
    }

    [Fact]
    public async Task A_step_without_a_log_line_to_wait_for_is_done_when_nothing_changes_for_a_while()
    {
        using var repo = WorkerRepo("\"compareLog\": \"^warn:\", \"quietMilliseconds\": 4000", $$"""[ {{Drop("drop-mug", "mug")}} ]""");
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
        Assert.Contains("file: outbox/mug.done: processed mug", repo.Read(".netanything/recording.json"));
    }

    [Fact]
    public async Task A_worker_that_is_slower_than_the_quiet_period_fails_the_gate()
    {
        using var repo = WorkerRepo();
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("worker-slow", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("=== drop-mug", output);
    }

    [Fact]
    public async Task A_step_waits_for_its_log_line_and_fails_without_it()
    {
        using var repo = WorkerRepo(steps: $$"""[ {{Drop("drop-mug", "mug", ", \"waitForLog\": \"Processed mug\"")}}, {{Drop("drop-lamp", "lamp", ", \"waitForLog\": \"Never logged\"")}} ]""");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("drop-lamp: no log line matching 'Never logged'", output);
        Assert.DoesNotContain("drop-mug:", output);
    }

    [Fact]
    public async Task A_worker_whose_steps_change_nothing_watched_is_not_recorded()
    {
        using var repo = WorkerRepo("\"compareLog\": \"^never:\"",
            $$"""[ { "id": "nothing", "run": { "command": "dotnet", "args": ["{{ToolDll}}", "fixture-cli", "greet", "x"] } } ]""");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("no step of the worker changed anything", output);
    }

    [Theory]
    [InlineData("""{ "kind": "worker", "start": { "command": "dotnet" } }""", "nothing it changes")]
    [InlineData("""{ "kind": "worker", "start": { "command": "dotnet" }, "compareLog": "(" }""", "not a valid regular expression")]
    [InlineData("""{ "start": { "command": "dotnet" }, "baseUrl": "http://127.0.0.1:5106", "compareLog": "x" }""", "workers only")]
    public async Task Record_refuses_a_worker_config_that_cannot_be_compared(string config, string named)
    {
        using var repo = WorkerRepo();
        repo.Write(".netanything/config.json", config);
        repo.Commit("another config");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains(named, output);
    }

    [Fact]
    public async Task A_trigger_that_fails_fails_the_step()
    {
        using var repo = WorkerRepo(steps: $$"""[ { "id": "broken", "run": { "command": "dotnet", "args": ["{{ToolDll}}", "fixture-cli", "no-such-command"] } } ]""");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("broken", output);
        Assert.Contains("exited with code 2", output);
    }

    [Theory]
    [InlineData("""[ { "id": "a", "run": { "command": "dotnet" }, "method": "GET", "path": "/" } ]""", "not both")]
    [InlineData("""[ { "id": "a" } ]""", "not both and not neither")]
    [InlineData("""[ { "id": "a", "method": "GET", "path": "/" } ]""", "needs a baseUrl")]
    [InlineData("""[ { "id": "a", "args": ["x"] } ]""", "run command")]
    public async Task Record_refuses_a_worker_step_of_the_wrong_shape(string steps, string named)
    {
        using var repo = WorkerRepo(steps: steps);

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains(named, output);
    }
}
