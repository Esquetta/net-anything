namespace NetAnything.Tests;

/// <summary>setup tells the coding agent the rules; doctor says why a command would not run, without starting the app.</summary>
public class SetupAndDoctorTests
{
    private static TargetRepo RepoWithoutRecordingFolder()
    {
        var repo = new TargetRepo();
        Directory.Delete(Path.Combine(repo.Path, ".netanything"), recursive: true);
        repo.Commit("an app nobody has recorded yet");
        return repo;
    }

    [Fact]
    public async Task Setup_writes_the_agent_rules_a_skill_and_starter_files()
    {
        using var repo = RepoWithoutRecordingFolder();

        var (exitCode, output) = await repo.Run("", "setup");

        Assert.True(exitCode == 0, output);
        Assert.Contains("net-anything gate", repo.Read("AGENTS.md"));
        Assert.Contains("Do not edit anything in `.netanything/`", repo.Read("AGENTS.md"));
        Assert.Contains("--allow-unported", repo.Read("AGENTS.md"));
        Assert.Contains("AGENTS.md", repo.Read("CLAUDE.md"));
        Assert.StartsWith("---\nname: net-anything\n", repo.Read(".claude/skills/net-anything/SKILL.md").ReplaceLineEndings("\n"));
        Assert.Contains("\"baseUrl\"", repo.Read(".netanything/config.json"));
        Assert.Contains("\"method\"", repo.Read(".netanything/requests.json"));
        Assert.Contains("created  AGENTS.md", output);
    }

    [Fact]
    public async Task Setup_keeps_what_is_already_in_the_files_and_does_not_repeat_itself()
    {
        using var repo = new TargetRepo();
        repo.Write("AGENTS.md", "# House rules\n\nUse tabs.\n");
        var configBefore = repo.Read(".netanything/config.json");
        await repo.Run("", "setup");
        var afterFirstRun = repo.Read("AGENTS.md");

        var (exitCode, output) = await repo.Run("", "setup");

        Assert.True(exitCode == 0, output);
        Assert.StartsWith("# House rules\n\nUse tabs.\n", afterFirstRun.ReplaceLineEndings("\n"));
        Assert.Equal(afterFirstRun, repo.Read("AGENTS.md"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(afterFirstRun, "net-anything:start"));
        Assert.Equal(configBefore, repo.Read(".netanything/config.json"));
        Assert.Contains("unchanged  AGENTS.md", output);
    }

    [Fact]
    public async Task Setup_replaces_its_own_section_when_the_rules_change()
    {
        using var repo = new TargetRepo();
        repo.Write("AGENTS.md", "# House rules\n\n<!-- net-anything:start -->\nold rules\n<!-- net-anything:end -->\n\n## Later section\n");

        await repo.Run("", "setup");

        var agents = repo.Read("AGENTS.md").ReplaceLineEndings("\n");
        Assert.DoesNotContain("old rules", agents);
        Assert.Contains("net-anything gate", agents);
        Assert.StartsWith("# House rules\n", agents);
        Assert.EndsWith("## Later section\n", agents);
    }

    [Fact]
    public async Task Doctor_passes_a_repo_that_is_ready_to_gate()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("", "doctor");

        Assert.True(exitCode == 0, output);
        Assert.DoesNotContain("FAIL", output);
        Assert.Contains("ok    recording", output);
    }

    [Fact]
    public async Task Doctor_says_that_starter_files_still_need_filling_in()
    {
        using var repo = RepoWithoutRecordingFolder();
        await repo.Run("", "setup");

        var (exitCode, output) = await repo.Run("", "doctor");

        Assert.Equal(1, exitCode);
        Assert.Contains("FAIL  config", output);
        Assert.Contains("placeholder", output);
    }

    [Fact]
    public async Task Doctor_reports_an_app_left_running_on_the_address()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();
        using var stray = repo.StartStrayApp();

        var (exitCode, output) = await repo.Run("", "doctor");

        stray.Kill(entireProcessTree: true);
        Assert.Equal(1, exitCode);
        Assert.Contains("FAIL  address", output);
    }

    [Fact]
    public async Task Doctor_names_a_database_variable_that_is_not_set_without_printing_values()
    {
        using var repo = new TargetRepo(withDatabase: true);
        var output = new StringWriter();

        var exitCode = await Cli.RunAsync(["doctor"], output, repo.Path, new Dictionary<string, string>());

        Assert.Equal(1, exitCode);
        Assert.Contains("FAIL  database", output.ToString());
        Assert.Contains("FIXTURE_DB", output.ToString());
    }

    [Fact]
    public async Task Doctor_reports_a_recording_that_was_edited()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();
        var recorded = repo.Read(".netanything/recording.json");
        repo.Write(".netanything/recording.json", recorded.Replace("status: 400", "status: 404"));
        Assert.NotEqual(recorded, repo.Read(".netanything/recording.json"));

        var (exitCode, output) = await repo.Run("", "doctor");

        Assert.Equal(1, exitCode);
        Assert.Contains("FAIL  recording", output);
    }

    [Theory]
    [InlineData("# Rules\n\n<!-- net-anything:start -->\nhalf a section\n\n## My own notes\n")]
    [InlineData("# Rules\n\n<!-- net-anything:end -->\ntext\n<!-- net-anything:start -->\n")]
    [InlineData("<!-- net-anything:start -->\na\n<!-- net-anything:end -->\n<!-- net-anything:start -->\nb\n<!-- net-anything:end -->\n")]
    public async Task Setup_refuses_a_file_whose_markers_do_not_pair_up_and_leaves_it_alone(string agents)
    {
        using var repo = new TargetRepo();
        repo.Write("AGENTS.md", agents);

        var (exitCode, output) = await repo.Run("", "setup");

        Assert.Equal(1, exitCode);
        Assert.Contains("AGENTS.md", output);
        Assert.Equal(agents, repo.Read("AGENTS.md"));
    }

    [Fact]
    public async Task Setup_keeps_the_line_endings_of_a_file_it_adds_to()
    {
        using var repo = new TargetRepo();
        repo.Write("AGENTS.md", "# House rules\r\n\r\nUse tabs.\r\n");

        await repo.Run("", "setup");

        var agents = repo.Read("AGENTS.md");
        Assert.StartsWith("# House rules\r\n\r\nUse tabs.\r\n", agents);
        Assert.DoesNotContain("\n", agents.Replace("\r\n", ""));
    }

    [Fact]
    public async Task Setup_does_not_overwrite_a_skill_file_someone_wrote_by_hand()
    {
        using var repo = new TargetRepo();
        repo.Write(".claude/skills/net-anything/SKILL.md", "---\nname: net-anything\n---\nOur own workflow.\n");

        var (exitCode, output) = await repo.Run("", "setup");

        Assert.True(exitCode == 0, output);
        Assert.Contains("Our own workflow.", repo.Read(".claude/skills/net-anything/SKILL.md"));
        Assert.Contains("kept  .claude/skills/net-anything/SKILL.md", output);
    }

    [Fact]
    public async Task Setup_says_to_commit_what_it_wrote_before_recording()
    {
        using var repo = RepoWithoutRecordingFolder();

        var (_, output) = await repo.Run("", "setup");

        Assert.Contains("Commit", output);
        Assert.Contains("before you record", output);
    }

    [Fact]
    public async Task Doctor_reports_a_broken_config_and_still_runs_the_other_checks()
    {
        using var repo = new TargetRepo();
        repo.Write(".netanything/config.json", """{ "baseUrl": "http://127.0.0.1:5106" }""");

        var (exitCode, output) = await repo.Run("", "doctor");

        Assert.Equal(1, exitCode);
        Assert.Contains("FAIL  config", output);
        Assert.Contains("requests", output);
        Assert.DoesNotContain("Exception", output);
    }

    [Fact]
    public async Task Doctor_does_not_print_the_arguments_of_the_start_command()
    {
        using var repo = new TargetRepo();
        repo.Write(".netanything/config.json", repo.Read(".netanything/config.json").Replace("\"fixture\", \"{baseUrl}\"]", "\"fixture\", \"{baseUrl}\", \"--password=hunter2\"]"));

        var (_, output) = await repo.Run("", "doctor");

        Assert.DoesNotContain("hunter2", output);
    }

    [Fact]
    public async Task Doctor_says_when_there_is_no_recording_yet()
    {
        using var repo = new TargetRepo();

        var (exitCode, output) = await repo.Run("", "doctor");

        Assert.True(exitCode == 0, output);
        Assert.Contains("--    recording: none yet", output);
        Assert.Contains("net-anything record", output);
    }

    [Fact]
    public async Task Doctor_checks_the_recording_against_the_base_branch_it_is_given()
    {
        using var repo = new TargetRepo();
        repo.Git("branch", "-m", "develop");
        await repo.RecordAndCommit();

        var (withoutBase, _) = await repo.Run("", "doctor");
        var (withBase, output) = await repo.Run("", "doctor", "--base", "develop");

        Assert.Equal(1, withoutBase);
        Assert.True(withBase == 0, output);
    }
}