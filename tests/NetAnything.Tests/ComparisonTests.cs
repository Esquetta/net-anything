namespace NetAnything.Tests;

public class ComparisonTests
{
    private static Response Html(string id, int status, string body, params string[] cookies) =>
        new(id, status, new Dictionary<string, string> { ["content-type"] = "text/html" }, cookies, body);

    private static IReadOnlyList<StepDiff> Diff(Response recorded, Response current, params ScrubRule[] rules) =>
        Behaviour.Diff([Behaviour.View(recorded, rules)], [Behaviour.View(current, rules)]);

    [Fact]
    public void Identical_responses_match()
    {
        var diffs = Diff(Html("home", 200, "<h1>Shop</h1>"), Html("home", 200, "<h1>Shop</h1>"));

        Assert.Empty(diffs);
    }

    [Fact]
    public void A_changed_status_code_is_reported_for_its_step()
    {
        var diffs = Diff(Html("order", 400, "No such order."), Html("order", 404, "No such order."));

        var diff = Assert.Single(diffs);
        Assert.Equal("order", diff.StepId);
        Assert.Contains("-status: 400", diff.Lines);
        Assert.Contains("+status: 404", diff.Lines);
    }

    [Fact]
    public void A_scrub_rule_hides_a_value_that_changes_on_every_run()
    {
        var rule = new ScrubRule("random token", ["body"], "value=\"[^\"]+\"", "value=\"<TOKEN>\"");

        var diffs = Diff(Html("form", 200, "<input value=\"abc\" />"), Html("form", 200, "<input value=\"xyz\" />"), rule);

        Assert.Empty(diffs);
    }

    [Fact]
    public void A_scrub_rule_does_not_hide_a_change_next_to_the_scrubbed_value()
    {
        var rule = new ScrubRule("random token", ["body"], "value=\"[^\"]+\"", "value=\"<TOKEN>\"");

        var diffs = Diff(Html("form", 200, "<input value=\"abc\" /> Total 34.00"), Html("form", 200, "<input value=\"xyz\" /> Total 34.10"), rule);

        Assert.Single(diffs);
    }

    [Fact]
    public void Server_errors_are_compared_by_exception_type_not_message()
    {
        const string page = "<div class=\"titleerror\">InvalidOperationException: {0}</div>";

        Assert.Empty(Diff(Html("boom", 500, string.Format(page, "first")), Html("boom", 500, string.Format(page, "second"))));
    }

    [Fact]
    public void A_different_exception_type_is_a_difference()
    {
        var diffs = Diff(
            Html("boom", 500, "<div class=\"titleerror\">InvalidOperationException: x</div>"),
            Html("boom", 500, "<div class=\"titleerror\">ArgumentException: x</div>"));

        var diff = Assert.Single(diffs);
        Assert.Contains("+exception-type: ArgumentException", diff.Lines);
    }

    [Fact]
    public void Server_errors_without_a_recognisable_exception_type_are_compared_by_body()
    {
        Assert.Single(Diff(Html("boom", 500, "Out of stock"), Html("boom", 500, "Database is down")));
    }

    [Fact]
    public void A_proposed_rule_only_applies_to_the_steps_where_the_noise_was_seen()
    {
        const string seedId = "11111111-2222-3333-4444-555555555555";
        Response[] Run(string orderRef) =>
            [Html("order", 200, $"<p>Order {orderRef}</p>"), Html("product", 200, $"<p>Product {seedId}</p>")];
        var rules = Behaviour.ProposeRules(
            Run("3c0b9475-0d5a-44a8-bc82-49f17d026651"), Run("1d6a27d7-b86a-48a0-bc23-ed7eaf782a2e"), []).Rules.ToArray();

        var changedSeedId = Html("product", 200, "<p>Product 99999999-2222-3333-4444-555555555555</p>");

        Assert.Single(Diff(Run("x")[1], changedSeedId, rules));
    }

    [Fact]
    public void The_machine_name_is_scrubbed_by_a_rule_that_does_not_name_the_machine()
    {
        // Two runs on one machine agree, so only the catalogue can know the name will differ on another machine.
        Response[] Run(string machine) =>
            [Html("about", 200, $"<small>{machine}, now</small>"), Html("home", 200, "<p>Mugs</p>")];
        Behaviour.MachineNameOverride.Value = "RECORDBOX-7";
        var rules = Behaviour.ProposeRules(Run("RECORDBOX-7"), Run("RECORDBOX-7"), []).Rules.ToArray();
        var recorded = Behaviour.View(Run("RECORDBOX-7")[0], rules);

        // The same rule on a build server with another name.
        Behaviour.MachineNameOverride.Value = "ci-runner-42";
        var gated = Behaviour.View(Run("ci-runner-42")[0], rules);
        var otherText = Behaviour.View(Html("about", 200, "<small>RECORDBOX-7, now</small>"), rules);
        Behaviour.MachineNameOverride.Value = null;

        var rule = Assert.Single(rules);
        Assert.Equal(["about"], rule.Steps!);
        Assert.DoesNotContain("RECORDBOX", rule.Pattern, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<MACHINE>, now", string.Join("\n", recorded.Lines));
        Assert.Equal(recorded.Lines, gated.Lines);
        // Only the name of the machine that runs the gate is scrubbed; any other text is still compared.
        Assert.NotEqual(recorded.Lines, otherText.Lines);
    }

    [Fact]
    public void A_local_time_matches_on_a_machine_in_another_time_zone()
    {
        static Response Page(string time) => Html("order", 200, $"<p>Placed {time}</p><p>Since 2020-01-01T00:00:00+03:00</p>");
        ScrubRule[] rules;
        StepView recorded, switchedToUtc, gated, otherOffset;
        try
        {
            Behaviour.LocalOffsetOverride.Value = TimeSpan.FromHours(3);
            rules = Behaviour.ProposeRules([Page("11/30/2026 8:16:22 PM +03:00")], [Page("11/30/2026 8:16:29 PM +03:00")], []).Rules.ToArray();
            recorded = Behaviour.View(Page("11/30/2026 8:16:22 PM +03:00"), rules);
            // The same machine: an app that starts writing UTC instead of local time is still seen.
            switchedToUtc = Behaviour.View(Page("11/30/2026 5:16:22 PM +00:00"), rules);

            // A build server that runs in UTC.
            Behaviour.LocalOffsetOverride.Value = TimeSpan.Zero;
            gated = Behaviour.View(Page("12/3/2026 7:00:00 AM +00:00"), rules);
            otherOffset = Behaviour.View(Page("12/3/2026 7:00:00 AM +05:00"), rules);
        }
        finally
        {
            Behaviour.LocalOffsetOverride.Value = null;
        }

        Assert.Equal(recorded.Lines, gated.Lines);
        Assert.NotEqual(recorded.Lines, switchedToUtc.Lines);
        Assert.NotEqual(recorded.Lines, otherOffset.Lines);
        // An offset that is not next to the clock stays as it was: it is data, not the machine's time zone.
        Assert.Contains("2020-01-01T00:00:00+03:00", string.Join("\n", recorded.Lines));
        Assert.DoesNotContain(rules, rule => rule.Pattern.Contains("03:00", StringComparison.Ordinal));
    }

    [Fact]
    public void A_recording_made_in_UTC_keeps_the_offset_compared()
    {
        // On a machine in UTC an app writing UTC on purpose looks the same as one writing local time. Scrubbing the
        // offset there would let a change from UtcNow to Now pass on a machine elsewhere.
        static Response Page(string time) => Html("order", 200, $"<p>Placed {time}</p>");
        try
        {
            Behaviour.LocalOffsetOverride.Value = TimeSpan.Zero;
            var rules = Behaviour.ProposeRules([Page("2026-12-03T07:00:00+00:00")], [Page("2026-12-03T07:00:09+00:00")], []).Rules.ToArray();
            var recorded = Behaviour.View(Page("2026-12-03T07:00:00+00:00"), rules);

            Behaviour.LocalOffsetOverride.Value = TimeSpan.FromHours(3);
            var changedToLocal = Behaviour.View(Page("2026-12-03T10:00:00+03:00"), rules);

            Assert.DoesNotContain(rules, rule => rule.Pattern.Contains(Behaviour.LocalOffsetToken, StringComparison.Ordinal));
            Assert.NotEqual(recorded.Lines, changedToLocal.Lines);
        }
        finally
        {
            Behaviour.LocalOffsetOverride.Value = null;
        }
    }

    [Theory]
    [InlineData("12/3/2026 2:00:00 AM -05:00", "12/3/2026 2:00:09 AM -05:00")]
    [InlineData("2026-12-03T02:00:00-0500", "2026-12-03T02:00:09-0500")]
    public void A_negative_offset_without_a_space_or_a_colon_is_the_machine_offset_too(string first, string second)
    {
        static Response Page(string time) => Html("order", 200, $"<p>Placed {time}</p>");
        try
        {
            Behaviour.LocalOffsetOverride.Value = TimeSpan.FromHours(-5);
            var rules = Behaviour.ProposeRules([Page(first)], [Page(second)], []).Rules.ToArray();

            Assert.Contains("<LOCAL-OFFSET>", string.Join("\n", Behaviour.View(Page(first), rules).Lines));
        }
        finally
        {
            Behaviour.LocalOffsetOverride.Value = null;
        }
    }

    [Fact]
    public void Lines_in_another_order_are_shown_as_such()
    {
        var diff = Assert.Single(Diff(Html("check", 200, "a\nb"), Html("check", 200, "b\na")));

        Assert.Equal(["the same lines in another order:", "-status: 200", "-content-type: text/html", "-a", "-b", "+status: 200", "+content-type: text/html", "+b", "+a"], diff.Lines);
    }

    [Fact]
    public void The_machine_name_is_scrubbed_from_a_header()
    {
        static Response Run(string machine) =>
            new("home", 200, new Dictionary<string, string> { ["x-served-by"] = machine }, [], "<p>Mugs</p>");
        Behaviour.MachineNameOverride.Value = "RECORDBOX-7";
        var rules = Behaviour.ProposeRules([Run("RECORDBOX-7")], [Run("RECORDBOX-7")], []).Rules.ToArray();
        var recorded = Behaviour.View(Run("RECORDBOX-7"), rules);
        Behaviour.MachineNameOverride.Value = "ci-runner-42";
        var gated = Behaviour.View(Run("ci-runner-42"), rules);
        Behaviour.MachineNameOverride.Value = null;

        Assert.Contains("x-served-by: <MACHINE>", recorded.Lines);
        Assert.Equal(recorded.Lines, gated.Lines);
    }

    [Fact]
    public void A_rule_that_is_already_there_is_not_proposed_again()
    {
        static Response Run(string id) =>
            new(id, 200, new Dictionary<string, string> { ["x-served-by"] = "RECORDBOX-7" }, [], "<p>Mugs</p>");
        Behaviour.MachineNameOverride.Value = "RECORDBOX-7";
        Response[] run = [Run("home"), Run("items")];
        var first = Behaviour.ProposeRules(run, run, []).Rules.ToArray();
        var again = Behaviour.ProposeRules(run, run, first).Rules;
        // A rule that covers one of the steps leaves only the other to propose.
        var narrowed = Behaviour.ProposeRules(run, run, [.. first.Select(rule => rule with { Steps = ["home"] })]).Rules;
        Behaviour.MachineNameOverride.Value = null;

        Assert.NotEmpty(first);
        Assert.Empty(again);
        Assert.Equal(first.Length, narrowed.Count);
        Assert.All(narrowed, rule => Assert.Equal(["items"], rule.Steps ?? []));
    }

    [Fact]
    public void A_clock_rule_keeps_the_format_around_the_value_comparable()
    {
        Response[] Run(string time) => [Html("order", 200, $"<p>Placed {time}</p>")];
        var rules = Behaviour.ProposeRules(Run("2026-11-30T20:16:22Z"), Run("2026-11-30T20:16:29Z"), []).Rules.ToArray();

        Assert.Empty(Diff(Run("2026-11-30T20:16:22Z")[0], Run("2026-12-01T07:00:00Z")[0], rules));
        Assert.Single(Diff(Run("2026-11-30T20:16:22Z")[0], Run("2026-11-30T20:16:22+00:00")[0], rules));
    }

    [Fact]
    public void A_body_that_scrubbing_leaves_empty_is_flagged()
    {
        var rule = new ScrubRule("token", ["body"], "eyJ[\\w.-]+", "<JWT>");

        Assert.True(Behaviour.IsEntirelyScrubbed(Html("token", 200, "eyJabc.def.ghi"), [rule]));
        Assert.False(Behaviour.IsEntirelyScrubbed(Html("page", 200, "<p>eyJabc.def.ghi</p>"), [rule]));
    }

    [Fact]
    public void A_step_that_could_not_run_never_matches()
    {
        var failed = new Response("home", 0, new Dictionary<string, string>(), [], null, Error: "HttpRequestException");

        Assert.Single(Diff(failed, failed));
    }

    [Fact]
    public void A_step_missing_from_one_side_is_a_difference()
    {
        var diffs = Behaviour.Diff([Behaviour.View(Html("home", 200, "x"), [])], []);

        Assert.Equal("home", Assert.Single(diffs).StepId);
    }

    [Fact]
    public void An_incomparable_rule_blanks_one_step_body_but_still_compares_status()
    {
        var rule = new ScrubRule("lists framework internals", ["body"], "", "", Steps: ["services"], Incomparable: true);

        Assert.Empty(Diff(Html("services", 200, "605 rows"), Html("services", 200, "640 rows"), rule));
        Assert.Single(Diff(Html("services", 200, "605 rows"), Html("services", 500, "640 rows"), rule));
        Assert.Single(Diff(Html("other", 200, "605 rows"), Html("other", 200, "640 rows"), rule));
    }

    [Fact]
    public void Noise_seen_between_two_runs_is_explained_by_proposed_rules_with_reasons()
    {
        Response[] Run(string token, string guid, string time) =>
        [
            Html("home", 200, $"<input name=\"__RequestVerificationToken\" type=\"hidden\" value=\"{token}\" />",
                $".AspNetCore.Antiforgery.abc=CfDJ8{token}; path=/; httponly"),
            Html("order", 200, $"<p>Order {guid}</p><p>Placed {time}</p><p>Total 34.00</p>"),
        ];

        var proposal = Behaviour.ProposeRules(
            Run("aaa", "3c0b9475-0d5a-44a8-bc82-49f17d026651", "11/30/2026 8:16:22 PM +03:00"),
            Run("bbb", "1d6a27d7-b86a-48a0-bc23-ed7eaf782a2e", "11/30/2026 8:16:29 PM +03:00"),
            []);

        Assert.Empty(proposal.UnexplainedSteps);
        Assert.NotEmpty(proposal.Rules);
        Assert.All(proposal.Rules, rule => Assert.False(string.IsNullOrWhiteSpace(rule.Why)));
    }

    [Fact]
    public void A_clock_value_is_scrubbed_even_when_both_runs_fell_in_the_same_second()
    {
        RuleProposal proposal;
        try
        {
            // A machine outside UTC, whatever the machine running the test is set to.
            Behaviour.LocalOffsetOverride.Value = TimeSpan.FromHours(3);
            var now = DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(3)).ToString("M/d/yyyy h:mm:ss tt zzz", System.Globalization.CultureInfo.InvariantCulture);
            Response[] run = [Html("order", 200, $"<p>Placed {now}</p>")];
            proposal = Behaviour.ProposeRules(run, run, []);
        }
        finally
        {
            Behaviour.LocalOffsetOverride.Value = null;
        }

        // The clock, and the machine's offset written after it.
        Assert.Equal(["<DATETIME-12H>", "${1}${2}<LOCAL-OFFSET>"], proposal.Rules.Select(rule => rule.Replace));
    }

    [Fact]
    public void Rules_are_not_proposed_for_noise_that_is_not_there()
    {
        Response[] run = [Html("home", 200, "<h1>Shop</h1> 3c0b9475-0d5a-44a8-bc82-49f17d026651 since 3/14/2019 9:00:00 AM")];

        var proposal = Behaviour.ProposeRules(run, run, []);

        Assert.Empty(proposal.Rules);
    }

    [Fact]
    public void Noise_no_rule_explains_is_reported_as_unexplained()
    {
        var proposal = Behaviour.ProposeRules(
            [Html("items", 200, "{\"visits\":123456}")],
            [Html("items", 200, "{\"visits\":654321}")],
            []);

        Assert.Equal(["items"], proposal.UnexplainedSteps);
    }

    [Fact]
    public void The_exception_type_is_read_from_a_classic_asp_net_error_page()
    {
        const string page = "<h2> <i>{1}</i> </h2><b> Exception Details: </b>System.{0}: {1}<br><br>";

        Assert.Empty(Diff(Html("boom", 500, string.Format(page, "InvalidOperationException", "first")), Html("boom", 500, string.Format(page, "InvalidOperationException", "second"))));
        Assert.Contains("+exception-type: ArgumentException",
            Assert.Single(Diff(Html("boom", 500, string.Format(page, "InvalidOperationException", "x")), Html("boom", 500, string.Format(page, "ArgumentException", "x")))).Lines);
    }

    [Fact]
    public void Web_forms_state_fields_and_classic_session_cookies_are_explained_by_proposed_rules()
    {
        Response[] Run(string state, string session) =>
        [
            Html("form", 200,
                $"<input type=\"hidden\" name=\"__VIEWSTATE\" id=\"__VIEWSTATE\" value=\"{state}\" /><input type=\"hidden\" name=\"__EVENTVALIDATION\" id=\"__EVENTVALIDATION\" value=\"{state}x\" /><p>Total 34.00</p>",
                $"ASP.NET_SessionId={session}; path=/; HttpOnly", $"__RequestVerificationToken_L2FwcA2={state}; path=/; HttpOnly"),
        ];

        var proposal = Behaviour.ProposeRules(Run("/wEPDwUKLTk2", "kq1f4x"), Run("/wEPDwUJOTU4", "z9a2bb"), []);

        Assert.Empty(proposal.UnexplainedSteps);
        var rules = proposal.Rules.ToArray();
        Assert.Single(Diff(Run("a", "b")[0], Html("form", 200, Run("c", "d")[0].Body!.Replace("34.00", "35.00"), [.. Run("c", "d")[0].SetCookies]), rules));
    }

    [Theory]
    // What a logger writes: the time with a space, with the machine's offset or none, and a duration in parentheses.
    [InlineData("2026-12-07 12:55:11.170 +03:00 [INF] Started", "2026-12-07 12:55:14.902 +03:00 [INF] Started", "<DATETIME-SPACE> <LOCAL-OFFSET> [INF] Started")]
    [InlineData("2026-12-07 12:55:11.170 [INF] Started", "2026-12-07 12:55:14.902 [INF] Started", "<DATETIME-SPACE> [INF] Started")]
    [InlineData("2026-12-07 12:55:11,170 INFO Started", "2026-12-07 12:55:14,902 INFO Started", "<DATETIME-SPACE> INFO Started")]
    [InlineData("2026-12-07 12:55:11,170 +03:00 INFO Started", "2026-12-07 12:55:14,902 +03:00 INFO Started", "<DATETIME-SPACE> <LOCAL-OFFSET> INFO Started")]
    [InlineData("Completed (659 ms)", "Completed (457 ms)", "Completed (<ELAPSED>)")]
    [InlineData("{\"durationMilliseconds\":28,\"items\":3}", "{\"durationMilliseconds\":31,\"items\":3}", "{\"durationMilliseconds\":<ELAPSED>,\"items\":3}")]
    // A JSON number may have an exponent or a sign; nothing of it may be left to differ.
    [InlineData("{\"elapsedMilliseconds\":1e-5}", "{\"elapsedMilliseconds\":2.5E-6}", "{\"elapsedMilliseconds\":<ELAPSED>}")]
    [InlineData("{\"driftMilliseconds\":-3}", "{\"driftMilliseconds\":12}", "{\"driftMilliseconds\":<ELAPSED>}")]
    public void What_a_logger_writes_is_explained_by_proposed_rules(string first, string second, string recorded)
    {
        static Response Page(string line) => Html("log", 200, line);
        try
        {
            Behaviour.LocalOffsetOverride.Value = TimeSpan.FromHours(3);
            var proposal = Behaviour.ProposeRules([Page(first)], [Page(second)], []);

            Assert.Empty(proposal.UnexplainedSteps);
            Assert.Contains(recorded, Behaviour.View(Page(first), [.. proposal.Rules]).Lines);
        }
        finally
        {
            Behaviour.LocalOffsetOverride.Value = null;
        }
    }

    [Fact]
    public void A_rule_for_what_a_logger_writes_keeps_what_is_next_to_it_compared()
    {
        static Response Page(string time, int took, string level = "INF", int timeout = 30000) =>
            Html("log", 200, $"{time} [{level}] Completed ({took} ms) {{\"durationMilliseconds\":{took},\"timeoutMilliseconds\":{timeout}}}");
        var recorded = Page("2026-12-07 12:55:11.170", 28);
        var rules = Behaviour.ProposeRules([recorded], [Page("2026-12-07 12:55:14.902", 31)], []).Rules.ToArray();

        Assert.Empty(Diff(recorded, Page("2026-12-09 08:00:00.001", 7), rules));
        Assert.Single(Diff(recorded, Page("2026-12-09 08:00:00.001", 7, level: "WRN"), rules));
        // A setting under a key of the same kind is not a measurement: only the key that differed is scrubbed.
        Assert.Single(Diff(recorded, Page("2026-12-09 08:00:00.001", 7, timeout: 500), rules));
        Assert.Single(Diff(recorded, Html("log", 200, recorded.Body!.Replace("2026-12-07 12:55:11.170", "2026-12-07T12:55:11.170")), rules));
    }

    [Fact]
    public void A_time_that_changes_from_a_space_to_T_differs_also_where_both_forms_are_scrubbed()
    {
        static Response Page(string placed, string logged) => Html("order", 200, $"Placed {placed}\n{logged} [INF] Stored");
        var recorded = Page("2026-12-07T12:55:11Z", "2026-12-07 12:55:11.170");
        var rules = Behaviour.ProposeRules([recorded], [Page("2026-12-07T12:55:14Z", "2026-12-07 12:55:14.902")], []).Rules.ToArray();

        Assert.Equal(["<DATETIME>", "<DATETIME-SPACE>"], rules.Select(rule => rule.Replace));
        Assert.Empty(Diff(recorded, Page("2026-12-09T08:00:00Z", "2026-12-09 08:00:00.001"), rules));
        // Each form has a placeholder of its own, so a line that moves from one to the other is still seen.
        Assert.Single(Diff(recorded, Page("2026-12-09T08:00:00Z", "2026-12-09T08:00:00.001"), rules));
    }

    [Fact]
    public void A_measurement_seen_to_differ_in_one_step_is_scrubbed_in_every_step_that_shows_it()
    {
        // Two runs can print the same small number by chance; the next run prints another.
        static Response[] Run(int took) =>
        [
            Html("slow", 200, $"Completed ({took} ms) {{\"durationMilliseconds\":{took},\"timeoutMilliseconds\":30000}}"),
            Html("fast", 200, "Completed (3 ms) {\"durationMilliseconds\":3,\"timeoutMilliseconds\":30000}"),
            Html("other", 200, "Mugs"),
        ];
        var rules = Behaviour.ProposeRules(Run(659), Run(457), []).Rules.ToArray();
        var fast = Run(0)[1];

        Assert.All(rules, rule => Assert.Equal(["slow", "fast"], rule.Steps!));
        Assert.Empty(Diff(fast, Html("fast", 200, "Completed (4 ms) {\"durationMilliseconds\":4,\"timeoutMilliseconds\":30000}"), rules));
        // What never differed anywhere is still compared, also in a step whose measurements are scrubbed.
        Assert.Single(Diff(fast, Html("fast", 200, "Completed (3 ms) {\"durationMilliseconds\":3,\"timeoutMilliseconds\":500}"), rules));
    }

    [Fact]
    public void A_step_added_after_a_recording_gets_the_measurement_rules_that_recording_left()
    {
        static Response[] Run(int took) =>
        [
            Html("slow", 200, $"Completed ({took} ms) {{\"durationMilliseconds\":{took}}}"),
            Html("added", 200, "Completed (2 ms) {\"durationMilliseconds\":2}"),
        ];
        var earlier = Behaviour.ProposeRules([Run(659)[0]], [Run(457)[0]], []).Rules.ToArray();

        // The rules in the file hide the difference in the old step, so nothing differs any more when it is recorded again.
        var proposal = Behaviour.ProposeRules(Run(659), Run(457), earlier);

        Assert.Equal(2, earlier.Length);
        Assert.Equal(earlier.Select(rule => rule.Pattern), proposal.Rules.Select(rule => rule.Pattern));
        Assert.All(proposal.Rules, rule => Assert.Equal(["added"], rule.Steps!));
        // Recording once more adds nothing.
        Assert.Empty(Behaviour.ProposeRules(Run(659), Run(457), [.. earlier, .. proposal.Rules]).Rules);
    }

    [Fact]
    public void A_duration_in_parentheses_is_not_hidden_when_both_runs_agree()
    {
        // Nothing says it was measured: it may be a setting, and a changed setting must fail the gate.
        Response[] run = [Html("start", 200, "polling every (5000 ms)")];

        Assert.Empty(Behaviour.ProposeRules(run, run, []).Rules);
    }

    [Fact]
    public void A_folder_whose_name_starts_like_the_repository_is_not_the_repository()
    {
        var rule = new ScrubRule("The app prints where it runs.", ["body"], Behaviour.RepoPathToken, "<REPO>");
        var repo = Path.Combine(Path.GetTempPath(), "work", "shop");
        try
        {
            Behaviour.RepoPath.Value = repo;
            var view = Behaviour.View(Html("where", 200, $"old copy in {repo}-old, backup in {repo}.bak, data in {repo}/data. Run from {repo}."), [rule]);

            Assert.Contains($"old copy in {repo}-old, backup in {repo}.bak, data in <REPO>/data. Run from <REPO>.", view.Lines);
        }
        finally
        {
            Behaviour.RepoPath.Value = null;
        }
    }

    [Fact]
    public void A_time_written_with_a_space_is_not_hidden_when_both_runs_agree()
    {
        // What a program prints for a file's time has the same form. Hiding it is a human's decision; record warns.
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        Response[] run = [Html("info", 200, $"Last accessed: {now}")];

        Assert.Empty(Behaviour.ProposeRules(run, run, []).Rules);
    }

    [Fact]
    public void Values_close_to_the_clock_that_both_runs_agree_on_are_found_for_a_warning()
    {
        var now = DateTime.Now;
        string At(DateTime time, string format) => time.ToString(format, System.Globalization.CultureInfo.InvariantCulture);
        StepView[] views =
        [
            new("info", [$"stdout: Last accessed: {At(now, "yyyy-MM-dd HH:mm:ss")}", "stdout: Created: 2019-03-14 09:00:00", $"stdout: Opened {At(now, "d.M.yyyy HH:mm")}"]),
            new("report", [$"file: logs/pipeline-{At(now, "yyyyMMdd")}.log: 3 orders", "file: logs/pipeline-20190314.log: old", "stdout: order 12345678 of 2031-12-05, <DATETIME> +03:00"]),
            new("again", [$"stdout: see pipeline-{At(now, "yyyyMMdd")}.log"]),
        ];

        var found = Behaviour.ClockLookalikes(views);

        Assert.Equal(
            [(At(now, "yyyy-MM-dd HH:mm:ss"), "info"), (At(now, "d.M.yyyy HH:mm"), "info"), (At(now, "yyyyMMdd"), "report, again")],
            found.Select(value => (value.Value, string.Join(", ", value.Steps))));
    }

    [Fact]
    public void The_repository_path_is_scrubbed_by_a_rule_that_does_not_name_the_folder()
    {
        var rule = new ScrubRule("The app prints where it runs.", ["body"], Behaviour.RepoPathToken, "<REPO>");
        var recordedIn = Path.Combine(Path.GetTempPath(), "checkout-one", "shop");
        var gatedIn = Path.Combine(Path.GetTempPath(), "ci", "another-longer-folder");
        static Response Page(string repo) => Html("where", 200,
            $"data in {Path.Combine(repo, "data", "items.db")}, as a URI {repo.Replace('\\', '/')}/data, in JSON {{\"root\":\"{repo.Replace("\\", "\\\\")}\"}}, in JSON inside JSON {{\"plan\":\"{{\\\"root\\\":\\\"{repo.Replace("\\", "\\\\\\\\")}\\\"}}\"}}");
        try
        {
            Behaviour.RepoPath.Value = recordedIn;
            var recorded = Behaviour.View(Page(recordedIn), [rule]);
            Behaviour.RepoPath.Value = gatedIn;
            var gated = Behaviour.View(Page(gatedIn), [rule]);
            var elsewhere = Behaviour.View(Page(recordedIn), [rule]);
            Behaviour.RepoPath.Value = null;
            var noRepository = Behaviour.View(Page(recordedIn), [rule]);

            Assert.Contains($"data in <REPO>{Path.DirectorySeparatorChar}data{Path.DirectorySeparatorChar}items.db, as a URI <REPO>/data, in JSON {{\"root\":\"<REPO>\"}}, in JSON inside JSON {{\"plan\":\"{{\\\"root\\\":\\\"<REPO>\\\"}}\"}}", recorded.Lines);
            Assert.Equal(recorded.Lines, gated.Lines);
            // Only the folder of the checkout that is compared is scrubbed; another path is still text.
            Assert.NotEqual(recorded.Lines, elsewhere.Lines);
            Assert.NotEqual(recorded.Lines, noRepository.Lines);
        }
        finally
        {
            Behaviour.RepoPath.Value = null;
        }
    }

    [Fact]
    public void A_difference_beyond_the_cut_of_a_long_line_is_shown_with_its_surroundings()
    {
        static string Line(string tail) => "{\"padding\":\"" + new string('x', 700) + "\",\"tail\":\"" + tail + "\",\"more\":\"" + new string('y', 300) + "\"}";
        var output = new StringWriter();

        Commands.WriteDiffs(output, Diff(Html("soap", 200, Line("A") + "\nshort"), Html("soap", 200, Line("B") + "\nshort")));

        var lines = output.ToString().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Contains("\"tail\":\"A\"", lines[1]);
        Assert.Contains("\"tail\":\"B\"", lines[2]);
        Assert.EndsWith("[first difference at character 724 of 1036]", lines[1]);
        // Still cut: the head and the surroundings, not the whole line.
        Assert.True(lines[1].Length < 700, lines[1]);
    }

    [Fact]
    public void A_long_line_that_only_grew_is_said_to_end_where_the_other_goes_on()
    {
        var recorded = "-" + new string('x', 900);
        var output = new StringWriter();

        Commands.WriteDiffs(output, [new StepDiff("step", [recorded, "+" + new string('x', 900) + " and more"])]);

        var lines = output.ToString().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.EndsWith("[ends here after 901 characters; the other line goes on]", lines[1]);
        Assert.EndsWith("x and more [first difference at character 902 of 910]", lines[2]);
    }

    [Fact]
    public void A_long_line_without_a_counterpart_or_with_a_difference_in_its_head_is_cut_as_before()
    {
        var added = "+" + new string('z', 900);
        var changedEarly = new StepDiff("step", ["-A" + new string('x', 900), "+B" + new string('x', 900)]);
        var output = new StringWriter();

        Commands.WriteDiffs(output, [new StepDiff("new", [added]), changedEarly]);

        Assert.Equal(
            ["=== new", added[..400] + " ...", "=== step", ("-A" + new string('x', 900))[..400] + " ...", ("+B" + new string('x', 900))[..400] + " ..."],
            output.ToString().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }
}