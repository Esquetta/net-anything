namespace NetAnything.Tests;

/// <summary>
/// A port done route by route. A step the new app answers with "not found", where the original found something,
/// is a route that is not ported yet: the gate counts it and can leave it out while the port is under way.
/// The original is never started for this; what it would answer is the recording.
/// </summary>
public class UnportedRouteTests
{
    /// <param name="notPorted">Path prefixes the new app answers with 404, as an unfinished port would.</param>
    /// <param name="variant">A behaviour change in the routes the new app does serve.</param>
    /// <param name="requests">The request list, when the usual one does not show the case.</param>
    /// <param name="broken">Path prefixes the new app answers with 500: served, but wrong.</param>
    private static async Task<TargetRepo> Recorded(string notPorted, string variant = "", string? requests = null, string broken = "")
    {
        var repo = new TargetRepo();
        var toolDll = typeof(Cli).Assembly.Location.Replace("\\", "/");
        repo.Write(".netanything/config.json", repo.Read(".netanything/config.json").Replace(
            "\"baseUrl\"",
            $$"""
            "startAfter": { "command": "dotnet", "args": ["{{toolDll}}", "fixture", "{baseUrl}"],
                            "environment": { "NETANYTHING_FIXTURE_NOT_PORTED": "{{notPorted}}", "NETANYTHING_FIXTURE_BROKEN": "{{broken}}", "NETANYTHING_FIXTURE_VARIANT": "{{variant}}" } },
              "baseUrl"
            """));
        if (requests is not null)
        {
            repo.Write(".netanything/requests.json", requests);
        }

        repo.Commit("an original and a port that is under way");
        var output = new StringWriter();
        Assert.True(await Cli.RunAsync(["record"], output, repo.Path) == 0, output.ToString());
        repo.Commit("record behaviour");
        return repo;
    }

    private static async Task<(int ExitCode, string Output)> Gate(TargetRepo repo, params string[] options)
    {
        var output = new StringWriter();
        var exitCode = await Cli.RunAsync(["gate", .. options], output, repo.Path);
        return (exitCode, output.ToString());
    }

    [Fact]
    public async Task While_a_port_is_under_way_the_gate_can_pass_and_says_how_far_it_has_come()
    {
        using var repo = await Recorded(notPorted: "/orders,/me");

        var (exitCode, output) = await Gate(repo, "--allow-unported");

        Assert.True(exitCode == 0, output);
        Assert.Contains("5 of 8 steps served by the new app", output);
        Assert.Contains("not ported yet: order, order-missing, me", output);
        // A pass that leaves steps out must not read as finished work.
        Assert.Contains("PASS WITH UNPORTED STEPS: not done", output);
        Assert.DoesNotMatch(@"(?m)^PASS\s*$", output);
    }

    [Fact]
    public async Task The_work_is_not_done_while_any_step_is_not_ported()
    {
        using var repo = await Recorded(notPorted: "/me");

        var (exitCode, output) = await Gate(repo);

        Assert.Equal(1, exitCode);
        Assert.Contains("7 of 8 steps served by the new app", output);
        Assert.Contains("not ported yet: me", output);
        // Without the option the missing answer is a difference like any other.
        Assert.Contains("=== me", output);
        Assert.Matches(@"(?m)^FAIL\s*$", output);
    }

    [Fact]
    public async Task A_port_that_serves_every_route_passes_and_mentions_no_unported_step()
    {
        using var repo = await Recorded(notPorted: "");

        var (exitCode, output) = await Gate(repo);
        var (allowedExitCode, allowedOutput) = await Gate(repo, "--allow-unported");

        Assert.True(exitCode == 0, output);
        Assert.Matches(@"(?m)^PASS\s*$", output);
        Assert.DoesNotContain("not ported", output);
        // The option changes nothing when there is nothing to leave out.
        Assert.True(allowedExitCode == 0, allowedOutput);
        Assert.Matches(@"(?m)^PASS\s*$", allowedOutput);
    }

    [Fact]
    public async Task Without_the_option_a_step_blocked_by_an_unported_one_fails_the_gate()
    {
        using var repo = await Recorded(notPorted: "/", requests: """
            [
              { "id": "home", "method": "GET", "path": "/" },
              { "id": "add-item", "method": "POST", "path": "/items", "antiforgeryFrom": "home", "form": { "name": "Lamp" } }
            ]
            """);

        var (exitCode, output) = await Gate(repo);

        Assert.Equal(1, exitCode);
        Assert.Contains("=== add-item", output);
        Assert.Contains("no anti-forgery token", output);
    }

    [Fact]
    public async Task A_ported_route_that_behaves_differently_fails_even_when_unported_steps_are_allowed()
    {
        using var repo = await Recorded(notPorted: "/me", variant: "body");

        var (exitCode, output) = await Gate(repo, "--allow-unported");

        Assert.Equal(1, exitCode);
        Assert.Contains("=== items", output);
        Assert.DoesNotContain("=== me", output);
    }

    [Fact]
    public async Task A_route_that_fails_in_the_new_app_is_a_difference_not_an_unported_step()
    {
        using var repo = await Recorded(notPorted: "", broken: "/me");

        var (exitCode, output) = await Gate(repo, "--allow-unported");

        Assert.Equal(1, exitCode);
        Assert.Contains("=== me", output);
        Assert.DoesNotContain("not ported yet", output);
    }

    [Fact]
    public async Task A_step_recorded_as_not_found_is_compared_as_usual()
    {
        using var repo = await Recorded(notPorted: "", requests: """[ { "id": "nowhere", "method": "GET", "path": "/nowhere" }, { "id": "items", "method": "GET", "path": "/items" } ]""");

        var (exitCode, output) = await Gate(repo);

        Assert.True(exitCode == 0, output);
        Assert.DoesNotContain("not ported", output);
    }

    [Fact]
    public async Task A_step_that_needs_a_value_from_an_unported_step_is_unported_too()
    {
        using var repo = await Recorded(notPorted: "/items", requests: """
            [
              { "id": "items", "method": "GET", "path": "/items", "capture": { "itemId": "\"id\":(\\d+)" } },
              { "id": "order", "method": "GET", "path": "/orders/{{itemId}}" },
              { "id": "me", "method": "GET", "path": "/me" }
            ]
            """);

        var (exitCode, output) = await Gate(repo, "--allow-unported");

        Assert.True(exitCode == 0, output);
        Assert.Contains("1 of 3 steps served by the new app", output);
        Assert.Contains("not ported yet: items, order", output);
    }

    [Fact]
    public async Task A_form_whose_token_page_is_not_ported_is_unported_too()
    {
        using var repo = await Recorded(notPorted: "/", requests: """
            [
              { "id": "home", "method": "GET", "path": "/" },
              { "id": "add-item", "method": "POST", "path": "/items", "antiforgeryFrom": "home", "form": { "name": "Lamp" } }
            ]
            """);

        var (exitCode, output) = await Gate(repo, "--allow-unported");

        Assert.True(exitCode == 0, output);
        Assert.Contains("not ported yet: home, add-item", output);
    }
}
