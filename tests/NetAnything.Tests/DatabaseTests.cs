namespace NetAnything.Tests;

/// <summary>What a request leaves behind in the database is part of the recorded behaviour.</summary>
public class DatabaseTests
{
    private static Response Step(string id, params string[] database) =>
        new(id, 200, new Dictionary<string, string>(), [], "ok", Database: database);

    [Fact]
    public void Database_changes_are_compared_whatever_order_the_rows_came_in()
    {
        var recorded = Behaviour.View(Step("order", "shop.Orders + Id=1", "shop.Lines + Id=7"), []);
        var current = Behaviour.View(Step("order", "shop.Lines + Id=7", "shop.Orders + Id=1"), []);

        Assert.Empty(Behaviour.Diff([recorded], [current]));
        Assert.Contains("database: shop.Orders + Id=1", recorded.Lines);
    }

    [Fact]
    public void A_different_stored_value_is_a_difference_even_when_the_response_is_the_same()
    {
        var diffs = Behaviour.Diff(
            [Behaviour.View(Step("add", "shop.Items + Id=2, Price=8.5"), [])],
            [Behaviour.View(Step("add", "shop.Items + Id=2, Price=0"), [])]);

        Assert.Contains("+database: shop.Items + Id=2, Price=0", Assert.Single(diffs).Lines);
    }

    [Fact]
    public void Generated_keys_and_clock_values_in_stored_rows_are_explained_by_proposed_rules()
    {
        Response[] Run(string id, string time) => [Step("order", $"shop.Orders + Id={id}, PlacedAt={time}, Total=34")];

        var proposal = Behaviour.ProposeRules(
            Run("3c0b9475-0d5a-44a8-bc82-49f17d026651", "2026-11-30T20:16:22.1234567+03:00"),
            Run("1d6a27d7-b86a-48a0-bc23-ed7eaf782a2e", "2026-11-30T20:16:29.7654321+03:00"),
            []);

        Assert.Empty(proposal.UnexplainedSteps);
        Assert.All(proposal.Rules, rule => Assert.Contains("database", rule.In));
    }

    [Fact]
    public async Task The_recording_holds_the_starting_data_and_what_each_request_changed()
    {
        using var repo = new TargetRepo(withDatabase: true);
        await repo.RecordAndCommit();

        var recording = repo.Read(".netanything/recording.json");

        Assert.Contains("database: shop.Items + Id=1, Name=Mug, Price=8.5", recording);
        Assert.Contains("database: shop.Items + Id=2, Name=Mug, Price=8.5", recording);
        Assert.Contains("database: shop.Orders + Id=<GUID>", recording);
    }

    [Fact]
    public async Task Gate_passes_when_requests_leave_the_same_data_behind()
    {
        using var repo = new TargetRepo(withDatabase: true);
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
        Assert.Contains("11/11 steps match", output);
    }

    [Fact]
    public async Task Gate_fails_when_a_request_stores_something_else_but_answers_the_same()
    {
        using var repo = new TargetRepo(withDatabase: true);
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("database", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("10/11 steps match", output);
        Assert.Contains("=== add-item", output);
        Assert.Contains("+database: shop.Items + Id=2, Name=Mug, Price=0", output);
    }

    [Fact]
    public async Task Record_refuses_a_database_without_a_reset_command()
    {
        using var repo = new TargetRepo(withDatabase: true);
        repo.Write(".netanything/config.json", System.Text.RegularExpressions.Regex.Replace(repo.Read(".netanything/config.json"), "\"resetDatabase\": \\{[^}]*\\},", ""));
        repo.Commit("no reset command");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("resetDatabase", output);
    }

    [Fact]
    public async Task Record_refuses_to_run_when_the_connection_string_variable_is_not_set()
    {
        using var repo = new TargetRepo(withDatabase: true);

        var output = new StringWriter();
        var exitCode = await Cli.RunAsync(["record"], output, repo.Path, new Dictionary<string, string>());

        Assert.Equal(1, exitCode);
        Assert.Contains("FIXTURE_DB is not set", output.ToString());
    }

    [Fact]
    public async Task Record_refuses_a_baseline_whose_reset_command_does_not_reset()
    {
        using var repo = new TargetRepo(withDatabase: true);
        repo.Write(".netanything/config.json", repo.Read(".netanything/config.json").Replace("\"fixture-reset\"", "\"fixture-reset\", \"--nothing\""));
        repo.Commit("a reset that resets nothing");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("two runs of the unchanged app differ", output);
    }
}
