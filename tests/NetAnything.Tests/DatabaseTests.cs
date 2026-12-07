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
    public void Generated_keys_are_numbered_so_that_the_same_key_stays_recognisable()
    {
        const string a = "3c0b9475-0d5a-44a8-bc82-49f17d026651", b = "1d6a27d7-b86a-48a0-bc23-ed7eaf782a2e";

        var numbered = Databases.NumberGuids([[$"shop.Orders + Id={a}, Total=10", $"shop.Orders + Id={b}, Total=20"], [$"shop.Orders ~ Id={b} | Status: Open -> Cancelled"]]);

        Assert.Equal(["shop.Orders + Id=<GUID shop.Orders.Id#1>, Total=10", "shop.Orders + Id=<GUID shop.Orders.Id#2>, Total=20"], numbered[0]);
        Assert.Equal(["shop.Orders ~ Id=<GUID shop.Orders.Id#2> | Status: Open -> Cancelled"], numbered[1]);
    }

    [Fact]
    public void Numbering_does_not_depend_on_the_order_the_database_returned_the_rows_in()
    {
        const string a = "3c0b9475-0d5a-44a8-bc82-49f17d026651", b = "1d6a27d7-b86a-48a0-bc23-ed7eaf782a2e";

        var first = Databases.NumberGuids([[$"shop.Orders + Id={a}, Total=10", $"shop.Orders + Id={b}, Total=20"]]);
        var second = Databases.NumberGuids([[$"shop.Orders + Id={a}, Total=20", $"shop.Orders + Id={b}, Total=10"]]);

        Assert.Equal(first[0], second[0]);
    }

    [Fact]
    public void A_new_generated_value_in_one_column_does_not_renumber_the_keys_of_another()
    {
        const string role = "3c0b9475-0d5a-44a8-bc82-49f17d026651", stamp = "00000000-0d5a-44a8-bc82-49f17d026651", user = "1d6a27d7-b86a-48a0-bc23-ed7eaf782a2e";

        var before = Databases.NumberGuids([[$"id.Roles + ConcurrencyStamp=NULL, Id={role}", $"id.Users + Id={user}"]]);
        var after = Databases.NumberGuids([[$"id.Roles + ConcurrencyStamp={stamp}, Id={role}", $"id.Users + Id={user}"]]);

        Assert.Equal(before[0][1], after[0][1]);
        Assert.Equal("id.Roles + ConcurrencyStamp=<GUID id.Roles.ConcurrencyStamp#1>, Id=<GUID id.Roles.Id#1>", after[0][0]);
    }

    [Fact]
    public void A_clock_column_is_scrubbed_without_hiding_other_dates_in_the_same_row()
    {
        Response[] Run(string placedAt, string shipDate) => [Step("order", $"shop.Orders + Id=1, PlacedAt={placedAt}, ShipDate={shipDate}, Total=34")];
        var rules = Behaviour.ProposeRules(
            Run("2026-11-30T20:16:22.1234567+03:00", "2031-12-05T00:00:00.0000000"),
            Run("2026-11-30T20:16:29.7654321+03:00", "2031-12-05T00:00:00.0000000"),
            []).Rules.ToArray();

        var recorded = Behaviour.View(Run("2026-11-30T20:16:22.1234567+03:00", "2031-12-05T00:00:00.0000000")[0], rules);
        var laterRun = Behaviour.View(Run("2027-01-02T08:00:00.0000000+03:00", "2031-12-05T00:00:00.0000000")[0], rules);
        var shiftedShipDate = Behaviour.View(Run("2027-01-02T08:00:00.0000000+03:00", "2031-12-04T21:00:00.0000000")[0], rules);

        Assert.Empty(Behaviour.Diff([recorded], [laterRun]));
        Assert.Single(Behaviour.Diff([recorded], [shiftedShipDate]));
    }

    [Fact]
    public void A_clock_column_rule_that_is_already_there_is_not_proposed_again()
    {
        var now = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz", System.Globalization.CultureInfo.InvariantCulture);
        Response[] run = [Step("order", $"shop.Orders + Id=1, PlacedAt={now}, Total=34")];

        var first = Behaviour.ProposeRules(run, run, []).Rules.ToArray();
        var again = Behaviour.ProposeRules(run, run, first).Rules;

        Assert.Contains(first, rule => rule.Why.Contains("shop.Orders.PlacedAt"));
        Assert.Empty(again);
    }

    [Fact]
    public void A_stored_password_hash_is_scrubbed_even_when_both_runs_stored_the_same_one()
    {
        Response[] run = [Step(Response.StartStep, "identity.AspNetUsers + Id=1, PasswordHash=AQAAAAIAAYagAAAAEJx0k3vQ1mXl0pS9hY2c7w==")];

        var rules = Behaviour.ProposeRules(run, run, []).Rules.ToArray();

        Assert.DoesNotContain("AQAAAA", string.Join('\n', Behaviour.View(run[0], rules).Lines));
    }

    [Fact]
    public void Stored_values_that_look_alike_are_rendered_differently()
    {
        Assert.NotEqual(Databases.Render(DBNull.Value), Databases.Render("NULL"));
        Assert.NotEqual(Databases.Render("a\nb"), Databases.Render("a\\nb"));
        Assert.NotEqual(Databases.Render("a\r\nb"), Databases.Render("a\nb"));
    }

    [Fact]
    public async Task Record_refuses_a_connection_string_written_into_the_committed_config()
    {
        using var repo = new TargetRepo(withDatabase: true);
        repo.Write(".netanything/config.json", repo.Read(".netanything/config.json").Replace("\"fixture\", \"{baseUrl}\"] }", "\"fixture\", \"{baseUrl}\"], \"environment\": { \"FIXTURE_DB\": \"Data Source=x.db;Password=secret\" } }"));
        repo.Commit("connection string in the config");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("FIXTURE_DB must not be set in", output);
        Assert.DoesNotContain("secret", output);
    }

    [Fact]
    public async Task The_recording_holds_the_starting_data_and_what_each_request_changed()
    {
        using var repo = new TargetRepo(withDatabase: true);
        await repo.RecordAndCommit();

        var recording = repo.Read(".netanything/recording.json");

        Assert.Contains("database: shop.Items + Id=1, Name=Mug, Price=8.5", recording);
        Assert.Contains("database: shop.Items + Id=2, Name=Mug, Price=8.5", recording);
        Assert.Contains("database: shop.Orders + Id=<GUID shop.Orders.Id#1>, PlacedAt=<DATETIME>", recording);
        Assert.Contains("database: shop.Items columns: Id, Name, Price", recording);
    }

    [Fact]
    public async Task Gate_passes_when_requests_leave_the_same_data_behind()
    {
        using var repo = new TargetRepo(withDatabase: true);
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
        // The starting data is not a step: the count is the requests, as in "N of M steps served".
        Assert.Matches(@"(?m)^10/10 steps match\.\s*$", output);
    }

    [Fact]
    public async Task Gate_fails_when_the_app_starts_with_other_data_and_says_so_apart_from_the_steps()
    {
        using var repo = new TargetRepo(withDatabase: true);
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("seed", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("10/10 steps match; the starting data differs.", output);
        Assert.Contains("=== (start)", output);
        Assert.Matches(@"(?m)^FAIL\s*$", output);
    }

    [Fact]
    public async Task Gate_fails_when_a_request_stores_something_else_but_answers_the_same()
    {
        using var repo = new TargetRepo(withDatabase: true);
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("database", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("9/10 steps match", output);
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
