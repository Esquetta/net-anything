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
}