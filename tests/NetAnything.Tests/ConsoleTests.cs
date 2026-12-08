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

    [Fact]
    public async Task Recording_again_adds_no_rule_that_is_already_in_the_file()
    {
        using var repo = ConsoleRepo();
        var (firstExit, firstOutput) = await repo.Run("", "record");
        Assert.True(firstExit == 0, firstOutput);
        var rules = repo.Read(".netanything/scrub.json");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.True(exitCode == 0, output);
        Assert.Contains("\"why\"", rules);
        Assert.Equal(rules, repo.Read(".netanything/scrub.json"));
        Assert.DoesNotContain("new scrub rule", output);
    }

    private static string Script(TargetRepo repo, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            repo.Write(path + ".cmd", "@echo script says %1\r\n");
            return path + ".cmd";
        }

        repo.Write(path + ".sh", "#!/bin/sh\necho \"script says $1\"\n");
        File.SetUnixFileMode(Path.Combine(repo.Path, path + ".sh"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path + ".sh";
    }

    [Theory]
    // From the repository, written with forward slashes; and from the start's own working directory.
    [InlineData("tools/bin/hello", null)]
    [InlineData("bin/hello", "tools")]
    public async Task A_relative_command_is_found_from_its_working_directory(string command, string? workingDirectory)
    {
        using var repo = new TargetRepo();
        var script = Path.GetFileName(Script(repo, "tools/bin/hello"));
        var start = $$"""{ "command": "{{Path.GetDirectoryName(command)!.Replace('\\', '/')}}/{{script}}"{{(workingDirectory is null ? "" : $", \"workingDirectory\": \"{workingDirectory}\"")}} }""";
        repo.Write(".netanything/config.json", $$"""{ "kind": "console", "build": {{start}}, "start": {{start}} }""");
        repo.Write(".netanything/requests.json", """[ { "id": "hello", "args": ["Mug"] } ]""");
        repo.Commit("a program started by a relative path");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.True(exitCode == 0, output);
        Assert.Contains("stdout: script says Mug", repo.Read(".netanything/recording.json"));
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

    [Fact]
    public async Task A_build_command_runs_first_and_a_failing_build_stops_the_run_with_its_output()
    {
        var toolDll = typeof(Cli).Assembly.Location.Replace("\\", "/");
        string Config(string buildArgs) => $$"""
            {
              "kind": "console",
              "build": { "command": "dotnet", "args": ["{{toolDll}}", "fixture-cli", {{buildArgs}}] },
              "start": { "command": "dotnet", "args": ["{{toolDll}}", "fixture-cli"] }
            }
            """;
        using var builds = ConsoleRepo(Config("\"greet\", \"build\""), """[ { "id": "greet", "args": ["greet", "Mug"] } ]""");
        using var breaks = ConsoleRepo(Config("\"no-such-command\""), """[ { "id": "greet", "args": ["greet", "Mug"] } ]""");

        var (builtExit, builtOutput) = await builds.Run("", "record");
        var (brokenExit, brokenOutput) = await breaks.Run("", "record");

        Assert.True(builtExit == 0, builtOutput);
        // What the build printed is not part of the program's behaviour.
        Assert.DoesNotContain("Hello, build!", builds.Read(".netanything/recording.json"));
        Assert.Equal(1, brokenExit);
        Assert.Contains("could not be built", brokenOutput);
        Assert.Contains("usage: fixture-cli", brokenOutput);
    }

    private static TargetRepo RepoWith(string steps)
    {
        var repo = ConsoleRepo(requests: steps);
        repo.Write("out/seed.txt", "seed\n");
        repo.Write("out/old.txt", "old\n");
        repo.Commit("files the program starts with");
        return repo;
    }

    [Fact]
    public async Task Files_that_were_there_before_are_put_back_and_their_changes_compared()
    {
        using var repo = RepoWith("""[ { "id": "edit", "args": ["edit-seed"] } ]""");
        await repo.RecordAndCommit();
        var recording = repo.Read(".netanything/recording.json");

        var (exitCode, output) = await repo.Run("cli-binary", "gate");

        Assert.Contains("file: out/seed.txt: edited", recording);
        Assert.Contains("file: out/old.txt deleted", recording);
        Assert.Contains("file: out/blob.bin sha256 ", recording);
        Assert.Equal("seed\n", repo.Read("out/seed.txt"));
        Assert.Equal("old\n", repo.Read("out/old.txt"));
        Assert.False(File.Exists(Path.Combine(repo.Path, "out", "blob.bin")));
        Assert.Equal(1, exitCode);
        Assert.Contains("+file: out/blob.bin sha256 ", output);
    }

    [Theory]
    [InlineData("link")]
    [InlineData("swap-out")]
    public async Task A_link_the_program_makes_is_never_followed(string command)
    {
        var outside = Directory.CreateTempSubdirectory("net-anything-outside-").FullName;
        File.WriteAllText(Path.Combine(outside, "precious.txt"), "keep me");
        using var repo = RepoWith($$"""[ { "id": "link", "args": ["{{command}}", "{{outside.Replace("\\", "/")}}"] } ]""");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.True(exitCode == 0, output);
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(outside, "precious.txt")));
        Assert.DoesNotContain("precious", repo.Read(".netanything/recording.json"));
        // The folder is a real folder again, with what it held before.
        Assert.Equal("seed\n", repo.Read("out/seed.txt"));
        Assert.False(new DirectoryInfo(Path.Combine(repo.Path, "out")).Attributes.HasFlag(FileAttributes.ReparsePoint));
        Directory.Delete(outside, recursive: true);
    }

    [Theory]
    [InlineData("validate", "cli-validate", "+exit-code: 1")]
    [InlineData("expires", "cli-expiry", "+stdout: the token expires in 3600 s")]
    [InlineData("crash-after-output", "cli-warning", "+stderr: warning: disk almost full")]
    public async Task What_a_rule_or_a_crash_must_not_hide_is_still_compared(string command, string variant, string expectedLine)
    {
        using var repo = ConsoleRepo(requests: $$"""[ { "id": "step", "args": ["{{command}}"] } ]""");
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run(variant, "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains(expectedLine, output);
    }

    [Fact]
    public async Task A_duration_printed_as_data_is_kept()
    {
        using var repo = ConsoleRepo(requests: """[ { "id": "timeout", "args": ["timeout"] } ]""");
        await repo.RecordAndCommit();

        Assert.Contains("stdout: configured timeout 00:30:00", repo.Read(".netanything/recording.json"));
    }

    [Fact]
    public async Task A_log_file_with_times_and_durations_is_recorded_at_the_first_try()
    {
        using var repo = ConsoleRepo(requests: """[ { "id": "log", "args": ["log"] } ]""");

        var (recordExit, recordOutput) = await repo.Run("", "record");
        Assert.True(recordExit == 0, recordOutput);
        repo.Commit("record behaviour");
        var (changedExit, changedOutput) = await repo.Run("cli-log", "gate");
        var (timeoutExit, timeoutOutput) = await repo.Run("cli-log-timeout", "gate");

        var recording = repo.Read(".netanything/recording.json");
        Assert.Matches(@"file: out/app\.log: <DATETIME-SPACE> \S+ \[INF\] Started", recording);
        Assert.Contains("file: out/app.log: <DATETIME-SPACE> [INF] Completed (<ELAPSED>)", recording);
        Assert.Contains("\\\"durationMilliseconds\\\":<ELAPSED>,\\\"timeoutMilliseconds\\\":30000", recording);
        Assert.DoesNotContain("warning:", recordOutput);
        // What stands next to the scrubbed values is still compared.
        Assert.Equal(1, changedExit);
        Assert.Contains("+file: out/app.log: <DATETIME-SPACE> [INF] Finished (<ELAPSED>)", changedOutput);
        Assert.Equal(1, timeoutExit);
        Assert.Contains("\"timeoutMilliseconds\":500", timeoutOutput);
    }

    [Fact]
    public async Task Record_warns_about_a_value_close_to_the_clock_that_both_runs_agree_on()
    {
        using var repo = ConsoleRepo(requests: """[ { "id": "greet", "args": ["greet", "Mug"] }, { "id": "daily", "args": ["daily"] } ]""");
        var today = DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        var (exitCode, output) = await repo.Run("", "record");

        // The day in a line and in a file name: recorded as they are, and named, because a gate tomorrow would differ.
        Assert.True(exitCode == 0, output);
        Assert.Contains($"stdout: Report of {today}, since 2019-03-14", repo.Read(".netanything/recording.json"));
        Assert.Contains($"warning: '{today}' in daily is the same in both runs and close to the clock", output);
        Assert.Contains($"warning: '{today.Replace("-", "")}' in daily is", output);
        Assert.DoesNotContain("2019-03-14'", output);
        Assert.DoesNotContain("new scrub rule", output);
    }

    [Fact]
    public async Task The_repository_folder_is_given_to_the_program_and_scrubbed_by_a_token()
    {
        var toolDll = typeof(Cli).Assembly.Location.Replace("\\", "/");
        using var repo = ConsoleRepo($$"""
            {
              "kind": "console",
              "start": { "command": "dotnet", "args": ["{{toolDll}}", "fixture-cli"], "environment": { "SHOP_PROFILE": "{repo}/profile" } }
            }
            """, """[ { "id": "profile", "args": ["env", "SHOP_PROFILE"] }, { "id": "data", "args": ["env", "SHOP_DATA"], "environment": { "SHOP_DATA": "{repo}/data" } }, { "id": "name", "args": ["greet", "{repo}"], "capture": { "name": "Hello, (.+)!" } }, { "id": "printed", "args": ["env", "SHOP_NAME"], "environment": { "SHOP_NAME": "{{name}}" } } ]""");
        repo.Write(".netanything/scrub.json", $$"""[ { "why": "The program prints where its profile is.", "in": ["body"], "pattern": "{{Behaviour.RepoPathToken}}", "replace": "<REPO>" } ]""");
        repo.Commit("a rule for the repository's folder");
        await repo.RecordAndCommit();
        // Another checkout of the same commits, in a folder of another name and length.
        var clone = Directory.CreateTempSubdirectory("net-anything-test-another-checkout-").FullName;
        try
        {
            repo.Git("clone", "-q", ".", clone);
            var output = new StringWriter();

            var exitCode = await Cli.RunAsync(["gate"], output, clone);

            var recording = repo.Read(".netanything/recording.json");
            Assert.Contains("stdout: <REPO>/profile", recording);
            Assert.Contains("stdout: <REPO>/data", recording);
            // The token is for what the config says. The same text printed by a program and captured is only text.
            Assert.Contains("\"stdout: {repo}\"", recording);
            Assert.True(exitCode == 0, output.ToString());
            Assert.Contains("4/4 steps match", output.ToString());
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(clone, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(clone, recursive: true);
        }
    }

    [Fact]
    public async Task Input_the_program_never_reads_does_not_hang_the_run()
    {
        var input = new string('x', 500_000);
        using var repo = ConsoleRepo(requests: $$"""[ { "id": "greet", "args": ["greet", "Mug"], "stdin": "{{input}}" } ]""");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.True(exitCode == 0, output);
    }

    [Theory]
    [InlineData("""{ "kind": "console", "start": { "command": "dotnet" }, "files": [".GIT/objects"] }""", """[ { "id": "a", "args": ["x"] } ]""", "files")]
    [InlineData("""{ "kind": "console", "start": { "command": "dotnet" }, "files": ["out/.git"] }""", """[ { "id": "a", "args": ["x"] } ]""", "files")]
    [InlineData("""{ "kind": "console", "start": { "command": "dotnet" }, "files": ["GIT~1"] }""", """[ { "id": "a", "args": ["x"] } ]""", "files")]
    [InlineData("""{ "kind": "console", "start": { "command": "dotnet" } }""", """[ { "id": "a", "method": "GET", "path": "/" } ]""", "method")]
    [InlineData("""{ "start": { "command": "dotnet" }, "baseUrl": "http://127.0.0.1:5106", "build": { "command": "dotnet" } }""", """[ { "id": "a", "method": "GET", "path": "/" } ]""", "build")]
    [InlineData("""{ "start": { "command": "dotnet" }, "baseUrl": "http://127.0.0.1:5106" }""", """[ { "id": "a", "args": ["x"] } ]""", "args")]
    [InlineData("""{ "kind": "mobile", "start": { "command": "dotnet" } }""", """[ { "id": "a", "args": ["x"] } ]""", "kind")]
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
