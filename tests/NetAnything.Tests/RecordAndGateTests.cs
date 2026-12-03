namespace NetAnything.Tests;

public class RecordAndGateTests
{
    [Fact]
    public async Task Gate_passes_when_the_app_still_behaves_as_recorded()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
        Assert.Contains("8/8 steps match", output);
    }

    [Fact]
    public async Task A_value_captured_from_one_response_is_used_in_a_later_request()
    {
        using var repo = new TargetRepo();
        repo.Write(".netanything/requests.json", """
            [
              { "id": "items", "method": "GET", "path": "/items", "capture": { "itemId": "\"id\":(\\d+)" } },
              { "id": "order", "method": "GET", "path": "/orders/{{itemId}}" }
            ]
            """);
        repo.Commit("use a captured id");
        await repo.RecordAndCommit();

        Assert.Contains("Total 34.00", repo.Read(".netanything/recording.json"));
    }

    [Fact]
    public async Task Record_fails_when_a_step_needs_a_value_that_was_never_captured()
    {
        using var repo = new TargetRepo();
        repo.Write(".netanything/requests.json", """[ { "id": "order", "method": "GET", "path": "/orders/{{itemId}}" } ]""");
        repo.Commit("use a value nobody captured");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("order: 'itemId' was not captured by an earlier step", output);
    }

    [Theory]
    [InlineData("status", "order-missing", "+status: 404")]
    [InlineData("body", "items", "9.50")]
    [InlineData("header", "items", "+cache-control: public, max-age=60")]
    [InlineData("cookie", "home", "-set-cookie:")]
    [InlineData("error-type", "boom", "+exception-type: ArgumentException")]
    public async Task Gate_fails_and_names_the_step_when_behaviour_changed(string variant, string step, string expectedLine)
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run(variant, "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("7/8 steps match", output);
        Assert.Contains($"=== {step}", output);
        Assert.Contains(expectedLine, output);
    }

    [Fact]
    public async Task Gate_passes_when_only_an_error_message_changed()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("error-message", "gate");

        Assert.True(exitCode == 0, output);
    }

    [Fact]
    public async Task Gate_fails_when_the_app_cannot_start()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("crash", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("could not be started", output);
    }

    [Fact]
    public async Task A_failed_run_shows_what_the_app_itself_printed()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();

        var (_, output) = await repo.Run("crash", "gate");

        Assert.Contains("Last output of the app", output);
        Assert.Contains("fixture: the crash variant refuses to start", output);
    }

    [Fact]
    public async Task An_error_the_app_logged_early_is_still_shown_after_a_lot_of_other_output()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();

        var (_, output) = await repo.Run("noisy-crash", "gate");

        Assert.Contains("seeding failed: the model has pending changes", output);
        Assert.DoesNotContain("request 150 handled", output);
        Assert.Contains("request 199 handled", output);
    }

    [Fact]
    public async Task A_passing_gate_does_not_show_the_apps_output()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
        Assert.DoesNotContain("Last output of the app", output);
    }

    [Fact]
    public async Task Record_refuses_a_baseline_that_differs_between_two_runs()
    {
        using var repo = new TargetRepo();

        var (exitCode, output) = await repo.Run("flaky", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("=== items", output);
        Assert.False(File.Exists(Path.Combine(repo.Path, ".netanything", "recording.json")));
    }

    [Fact]
    public async Task The_recording_holds_no_raw_tokens_or_cookie_values()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();

        var recording = repo.Read(".netanything/recording.json");

        Assert.DoesNotContain("CfDJ8", recording);
        Assert.DoesNotContain("eyJ", recording);
        Assert.Contains("<TOKEN>", recording);
    }

    [Fact]
    public async Task Gate_refuses_a_recording_edited_after_it_was_made()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();
        repo.Write(".netanything/recording.json", repo.Read(".netanything/recording.json").Replace("status: 400", "status: 404"));
        repo.Commit("make the gate agree with my change");

        var (exitCode, output) = await repo.Run("status", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("recording.json was changed after recording", output);
    }

    [Fact]
    public async Task Gate_refuses_a_scrub_rule_added_after_recording()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();
        repo.Write(".netanything/scrub.json", "[ { \"why\": \"x\", \"in\": [\"body\"], \"pattern\": \"\", \"replace\": \"\", \"steps\": [\"items\"], \"incomparable\": true },"
            + repo.Read(".netanything/scrub.json").TrimStart()[1..]);
        repo.Commit("hide the step that fails");

        var (exitCode, output) = await repo.Run("body", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("scrub.json was changed after recording", output);
    }

    [Fact]
    public async Task Gate_refuses_uncommitted_changes_to_the_recording_folder()
    {
        using var repo = new TargetRepo();
        var (recordExit, recordOutput) = await repo.Run("", "record");
        Assert.True(recordExit == 0, recordOutput);

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("uncommitted", output);
    }

    [Fact]
    public async Task Gate_refuses_a_recording_made_again_on_the_changed_app()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();
        repo.Git("switch", "-q", "-c", "upgrade");
        repo.Write("app.txt", "upgraded");
        repo.Commit("upgrade the app");
        var (recordExit, recordOutput) = await repo.Run("status", "record");
        Assert.True(recordExit == 0, recordOutput);
        repo.Commit("record again");

        var (exitCode, output) = await repo.Run("status", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("not part of main", output);
    }

    [Fact]
    public async Task Gate_refuses_a_recording_committed_together_with_app_changes()
    {
        using var repo = new TargetRepo();
        var (recordExit, recordOutput) = await repo.Run("", "record");
        Assert.True(recordExit == 0, recordOutput);
        repo.Write("app.txt", "changed in the same commit");
        repo.Commit("record and change the app");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("by itself", output);
    }

    [Fact]
    public async Task Record_refuses_to_run_on_uncommitted_app_changes()
    {
        using var repo = new TargetRepo();
        repo.Write("app.txt", "work in progress");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("uncommitted", output);
    }

    [Fact]
    public async Task Gate_passes_on_an_upgrade_branch_when_behaviour_is_unchanged()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();
        repo.Git("switch", "-q", "-c", "upgrade");
        repo.Write("app.txt", "upgraded");
        repo.Commit("upgrade the app");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
    }

    [Fact]
    public async Task Gate_refuses_a_recording_and_lock_edited_together_on_the_upgrade_branch()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();
        repo.Git("switch", "-q", "-c", "upgrade");
        // The changed behaviour is recorded while the app change itself stays out of the commit,
        // so the recording, its hashes and its base commit are all consistent.
        var (recordExit, recordOutput) = await repo.Run("status", "record");
        Assert.True(recordExit == 0, recordOutput);
        repo.Commit("consistent recording and lock, app untouched in this commit");

        var (exitCode, output) = await repo.Run("status", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("not part of main", output);
    }

    [Fact]
    public async Task Gate_refuses_to_run_when_something_already_answers_on_the_app_address()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();
        using var stray = repo.StartStrayApp();

        var (exitCode, output) = await repo.Run("status", "gate");

        stray.Kill(entireProcessTree: true);
        Assert.Equal(1, exitCode);
        Assert.Contains("already answering", output);
    }

    [Fact]
    public async Task Record_refuses_a_recording_folder_that_is_not_at_the_repo_root()
    {
        using var repo = new TargetRepo();
        Directory.Move(Path.Combine(repo.Path, ".netanything"), Path.Combine(Directory.CreateDirectory(Path.Combine(repo.Path, "sub")).FullName, ".netanything"));
        repo.Commit("move the folder");
        var output = new StringWriter();

        var exitCode = await Cli.RunAsync(["record"], output, Path.Combine(repo.Path, "sub"));

        Assert.Equal(1, exitCode);
        Assert.Contains("root of the git repository", output.ToString());
    }

    [Fact]
    public async Task Record_refuses_an_empty_request_list()
    {
        using var repo = new TargetRepo();
        repo.Write(".netanything/requests.json", "[]");
        repo.Commit("no requests");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("no steps", output);
    }

    [Fact]
    public async Task A_broken_scrub_rule_is_reported_in_one_line()
    {
        using var repo = new TargetRepo();
        repo.Write(".netanything/scrub.json", """[ { "why": "broken", "in": ["body"], "pattern": "(", "replace": "" } ]""");
        repo.Commit("broken rule");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.StartsWith("FAIL:", output);
        Assert.DoesNotContain("   at ", output);
    }

    [Fact]
    public async Task Gate_starts_the_changed_app_with_its_own_command_when_one_is_given()
    {
        using var repo = new TargetRepo();
        // The original is started as before; the changed app has another command, here one that behaves differently.
        repo.Write(".netanything/config.json", repo.Read(".netanything/config.json").Replace(
            "\"baseUrl\"",
            $"\"startAfter\": {{ \"command\": \"dotnet\", \"args\": [\"{typeof(Cli).Assembly.Location.Replace("\\", "/")}\", \"fixture\", \"{{baseUrl}}\"], \"environment\": {{ \"NETANYTHING_FIXTURE_VARIANT\": \"status\" }} }},\n  \"baseUrl\""));
        repo.Commit("two start commands");
        var recordOutput = new StringWriter();
        Assert.True(await Cli.RunAsync(["record"], recordOutput, repo.Path) == 0, recordOutput.ToString());
        repo.Commit("record behaviour");
        var gateOutput = new StringWriter();

        var exitCode = await Cli.RunAsync(["gate"], gateOutput, repo.Path);

        Assert.Contains("status: 400", repo.Read(".netanything/recording.json"));
        Assert.Equal(1, exitCode);
        Assert.Contains("+status: 404", gateOutput.ToString());
    }

    [Fact]
    public async Task A_request_can_send_a_body_and_headers_of_its_own()
    {
        using var repo = new TargetRepo();
        repo.Write(".netanything/requests.json", """
            [
              { "id": "items", "method": "GET", "path": "/items", "capture": { "itemId": "\"id\":(\\d+)" } },
              { "id": "soap", "method": "POST", "path": "/echo",
                "headers": { "Content-Type": "text/xml; charset=utf-8", "SOAPAction": "urn:shop/GetItem" },
                "body": "<Envelope><GetItem><id>{{itemId}}</id></GetItem></Envelope>" }
            ]
            """);
        repo.Commit("a request with a body");
        await repo.RecordAndCommit();

        var recording = repo.Read(".netanything/recording.json");

        Assert.Contains("POST text/xml; charset=utf-8 urn:shop/GetItem <Envelope><GetItem><id>1</id></GetItem></Envelope>", recording);
    }

    [Fact]
    public async Task A_recording_names_no_machine_so_it_can_be_gated_on_another()
    {
        using var repo = new TargetRepo();
        repo.Write(".netanything/requests.json", """[ { "id": "host", "method": "GET", "path": "/host" }, { "id": "items", "method": "GET", "path": "/items" } ]""");
        repo.Commit("a page that names the machine");
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
        Assert.Contains("Served by <MACHINE>.", repo.Read(".netanything/recording.json"));
        foreach (var file in new[] { "recording.json", "scrub.json" })
        {
            Assert.DoesNotContain(Environment.MachineName, repo.Read(".netanything/" + file), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task A_page_that_names_another_machine_still_fails_the_gate()
    {
        using var repo = new TargetRepo();
        repo.Write(".netanything/requests.json", """[ { "id": "host", "method": "GET", "path": "/host" } ]""");
        repo.Commit("a page that names the machine");
        await repo.RecordAndCommit();
        var output = new StringWriter();

        var exitCode = await Cli.RunAsync(["gate"], output, repo.Path, new Dictionary<string, string> { ["NETANYTHING_FIXTURE_HOST"] = "some-other-box" });

        Assert.Equal(1, exitCode);
        Assert.Contains("+Served by some-other-box.", output.ToString());
    }

    [Fact]
    public async Task Record_refuses_a_request_that_has_both_a_form_and_a_body()
    {
        using var repo = new TargetRepo();
        repo.Write(".netanything/requests.json", """[ { "id": "both", "method": "POST", "path": "/echo", "form": { "a": "b" }, "body": "x" } ]""");
        repo.Commit("form and body");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("both a form and a body", output);
    }
}