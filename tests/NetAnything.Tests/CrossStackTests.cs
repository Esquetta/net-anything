namespace NetAnything.Tests;

/// <summary>
/// Two web stacks write the same behaviour differently. Some of that is spelling and is always evened out;
/// the rest is only ignored when the config says so before recording.
/// </summary>
public class CrossStackTests
{
    private static Response Page(int status, string body, string contentType = "text/html; charset=utf-8", string[]? cookies = null, Dictionary<string, string>? headers = null) =>
        new("step", status, new Dictionary<string, string>(headers ?? []) { ["content-type"] = contentType }, cookies ?? [], body);

    private static IReadOnlyList<StepDiff> Diff(Response recorded, Response current, CompareOptions? compare = null) =>
        Behaviour.Diff([Behaviour.View(recorded, [], compare)], [Behaviour.View(current, [], compare)]);

    [Fact]
    public void Cookie_attributes_match_whatever_their_order_and_case()
    {
        Assert.Empty(Diff(
            Page(200, "x", cookies: ["id=abc; path=/; HttpOnly; SameSite=Lax"]),
            Page(200, "x", cookies: ["id=abc; path=/; samesite=lax; httponly"])));
    }

    [Theory]
    [InlineData("id=xyz; path=/; HttpOnly; SameSite=Lax")]
    [InlineData("id=abc; path=/; SameSite=Lax")]
    [InlineData("id=abc; path=/admin; HttpOnly; SameSite=Lax")]
    [InlineData("other=abc; path=/; HttpOnly; SameSite=Lax")]
    public void A_cookie_that_really_changed_is_a_difference(string changed)
    {
        Assert.Single(Diff(Page(200, "x", cookies: ["id=abc; path=/; HttpOnly; SameSite=Lax"]), Page(200, "x", cookies: [changed])));
    }

    [Fact]
    public void The_body_of_a_redirect_is_not_compared_but_its_target_is()
    {
        Response Redirect(string body, string location) => Page(302, body, headers: new() { ["location"] = location });

        Assert.Empty(Diff(Redirect("<html><head><title>Object moved</title></head></html>", "/"), Redirect("", "/")));
        // The content type describes the page that is not compared; a stack that sends no page sends no type.
        Assert.Empty(Diff(Redirect("<html></html>", "/"), new Response("step", 302, new Dictionary<string, string> { ["location"] = "/" }, [], "")));
        Assert.Single(Diff(Redirect("", "/"), Redirect("", "/login")));
    }

    [Fact]
    public void A_header_is_only_ignored_when_the_config_names_it()
    {
        var recorded = Page(200, "x", headers: new() { ["cache-control"] = "private" });
        var current = Page(200, "x");

        Assert.Single(Diff(recorded, current));
        Assert.Empty(Diff(recorded, current, new CompareOptions(IgnoreHeaders: ["Cache-Control"])));
    }

    [Fact]
    public void A_page_the_server_made_matches_an_empty_body_only_when_the_config_says_status_only()
    {
        var iis = Page(404, "<html><head><title>IIS 10.0 Detailed Error - 404.0 - Not Found</title></head><body>...</body></html>");
        var aspNet = Page(404, "<html><head><title>The resource cannot be found.</title></head><body bgcolor=\"white\">\n<span><H1>Server Error in '/' Application.<hr width=100% size=1 color=silver></H1></span></body></html>");
        var empty = new Response("step", 404, new Dictionary<string, string>(), [], "");
        var statusOnly = new CompareOptions(ServerPages: "status-only");

        Assert.Single(Diff(iis, empty));
        Assert.Empty(Diff(iis, empty, statusOnly));
        Assert.Empty(Diff(aspNet, empty, statusOnly));
        Assert.Single(Diff(iis, empty with { Status = 410 }, statusOnly));
    }

    [Fact]
    public void A_page_that_only_looks_like_the_servers_does_not_stand_in_for_a_recorded_one()
    {
        var statusOnly = new CompareOptions(ServerPages: "status-only");
        var recorded = Behaviour.View(new Response("step", 401, new Dictionary<string, string>(), [], ""), [], statusOnly);
        var leaking = Behaviour.View(Page(401, "<h1>Server Error in '/' Application.</h1><p>card 4111 1111 1111 1111</p>"), [], statusOnly, current: true);

        Assert.Single(Behaviour.Diff([recorded], [leaking]));
    }

    [Theory]
    [InlineData("location")]
    [InlineData("Set-Cookie")]
    public void A_config_cannot_switch_off_a_header_the_comparison_depends_on(string header)
    {
        Assert.Throws<ToolException>(() => new CompareOptions(IgnoreHeaders: [header]).Validate());
    }

    [Fact]
    public void An_error_body_the_app_wrote_is_still_compared_under_status_only()
    {
        var statusOnly = new CompareOptions(ServerPages: "status-only");

        Assert.Single(Diff(
            Page(400, "{\"errors\":{\"Name\":[\"required\"]}}", "application/json"),
            Page(400, "{\"errors\":{}}", "application/json"), statusOnly));
        Assert.Single(Diff(Page(400, "{\"errors\":{\"Name\":[\"required\"]}}", "application/json"), new Response("step", 400, new Dictionary<string, string>(), [], ""), statusOnly));
    }

    [Fact]
    public void Html_written_differently_matches_only_when_the_config_asks_for_structure()
    {
        const string old = "<div>\r\n    <table class=\"table striped\" id=\"items\">\r\n        <tr><td>It&#39;s a mug</td></tr>\r\n    </table>\r\n</div>";
        const string now = "<div>\n<table id=\"items\" class=\"striped table\">\n<tr><td>It&#x27;s a mug</td></tr>\n</table>\n\n</div>";

        Assert.Single(Diff(Page(200, old), Page(200, now)));
        Assert.Empty(Diff(Page(200, old), Page(200, now), new CompareOptions(Html: "structure")));
    }

    [Theory]
    [InlineData("<p class=\"a\">Total 34.00</p>", "<p class=\"a\">Total 35.00</p>")]
    [InlineData("<input data-val=\"true\" data-val-number=\"must be a number\" name=\"Id\" />", "<input data-val=\"true\" name=\"Id\" />")]
    [InlineData("<p class=\"a\">x</p>", "<p class=\"b\">x</p>")]
    [InlineData("<ul><li>one</li><li>two</li></ul>", "<ul><li>two</li><li>one</li></ul>")]
    [InlineData("<pre>a\n  b</pre>", "<pre>a\nb</pre>")]
    [InlineData("<p>a b</p>", "<p>ab</p>")]
    [InlineData("<tr data-id=\"5\"><td>A</td><td>B</td></tr>", "<tr data-id=\"6\"><td>AB</td></tr>")]
    [InlineData("<template><p>one</p></template>", "<template><p>two</p></template>")]
    [InlineData("<span>1</span> <span>000</span>", "<span>1</span><span>000</span>")]
    [InlineData("<b>Total:</b> 5", "<b>Total:</b>5")]
    [InlineData("<td>&nbsp;</td>", "<td></td>")]
    [InlineData("<!-- ko if: isAdmin --><p>x</p>", "<!-- ko if: true --><p>x</p>")]
    [InlineData("<!DOCTYPE html><html><body><p>x</p></body></html>", "<html><body><p>x</p></body></html>")]
    [InlineData("<p title='x&quot; type=&quot;y'>z</p>", "<p title=\"x\" type=\"y\">z</p>")]
    [InlineData("<p>&lt;b&gt;bold&lt;/b&gt;</p>", "<p><b>bold</b></p>")]
    public void Structural_html_comparison_still_sees_real_changes(string old, string now)
    {
        Assert.Single(Diff(Page(200, old), Page(200, now), new CompareOptions(Html: "structure")));
    }

    [Fact]
    public void Structural_comparison_leaves_bodies_that_are_not_html_alone()
    {
        var structure = new CompareOptions(Html: "structure");

        Assert.Single(Diff(Page(200, "{ \"a\": 1 }", "application/json"), Page(200, "{\"a\":1}", "application/json"), structure));
    }

    [Fact]
    public async Task Gate_lists_what_the_config_tells_it_not_to_compare()
    {
        using var repo = new TargetRepo();
        repo.Write(".netanything/config.json", repo.Read(".netanything/config.json").Replace(
            "\"baseUrl\"", "\"compare\": { \"ignoreHeaders\": [\"cache-control\"], \"serverPages\": \"status-only\", \"html\": \"structure\" },\n  \"baseUrl\""));
        repo.Commit("cross-stack options");
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
        Assert.Contains("not compared: the header cache-control", output);
        Assert.Contains("not compared: the body of an error page the server made", output);
        Assert.Contains("not compared: how HTML is written", output);
    }

    [Fact]
    public async Task Gate_fails_a_changed_header_that_is_not_on_the_ignore_list()
    {
        using var repo = new TargetRepo();
        repo.Write(".netanything/config.json", repo.Read(".netanything/config.json").Replace(
            "\"baseUrl\"", "\"compare\": { \"ignoreHeaders\": [\"pragma\"] },\n  \"baseUrl\""));
        repo.Commit("ignore another header");
        await repo.RecordAndCommit();

        var (exitCode, _) = await repo.Run("header", "gate");

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task Gate_refuses_a_recording_made_before_the_comparison_changed()
    {
        using var repo = new TargetRepo();
        await repo.RecordAndCommit();
        repo.Write(".netanything/recording.json", System.Text.RegularExpressions.Regex.Replace(repo.Read(".netanything/recording.json"), "\"format\": \\d+", "\"format\": 1"));
        repo.Commit("an old recording");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("another version", output);
    }

    [Fact]
    public void A_step_marked_incomparable_is_compared_by_status_alone_even_when_it_is_an_error()
    {
        // The two stacks name the same failure differently; a human can accept that for one step, with a reason.
        var rule = new ScrubRule("the anti-forgery exception has another name on the new stack", ["body"], "", "", Steps: ["step"], Incomparable: true);
        var old = Page(500, "<b> Exception Details: </b>System.Web.Mvc.HttpAntiForgeryException: missing<br>");
        var now = new Response("step", 500, new Dictionary<string, string>(), [], "Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException: missing");

        Assert.Single(Behaviour.Diff([Behaviour.View(old, [])], [Behaviour.View(now, [])]));
        Assert.Empty(Behaviour.Diff([Behaviour.View(old, [rule])], [Behaviour.View(now, [rule])]));
        Assert.Single(Behaviour.Diff([Behaviour.View(old, [rule])], [Behaviour.View(now with { Status = 400 }, [rule])]));
    }

    [Fact]
    public void An_incomparable_step_that_is_not_an_error_still_has_its_content_type_compared()
    {
        var rule = new ScrubRule("the report's bytes vary", ["body"], "", "", Steps: ["step"], Incomparable: true);

        Assert.Single(Behaviour.Diff(
            [Behaviour.View(Page(200, "%PDF-1.7 ...", "application/pdf"), [rule])],
            [Behaviour.View(Page(200, "<html>fallback page</html>"), [rule])]));
    }

    [Fact]
    public void An_incomparable_error_step_still_has_its_cookies_stored_data_and_calls_compared()
    {
        var rule = new ScrubRule("another exception name on the new stack", ["body"], "", "", Steps: ["step"], Incomparable: true);
        Response Failure(string cookie, string stored, string call) =>
            new("step", 500, new Dictionary<string, string>(), [cookie], "System.InvalidOperationException: x", Database: [stored], Outgoing: [call]);
        var recorded = Behaviour.View(Failure("a=1; path=/", "shop.Orders + Id=1", "payments POST /charge"), [rule]);

        Assert.Empty(Behaviour.Diff([recorded], [Behaviour.View(Failure("a=1; path=/", "shop.Orders + Id=1", "payments POST /charge") with { Body = "System.ArgumentException: y" }, [rule])]));
        Assert.Single(Behaviour.Diff([recorded], [Behaviour.View(Failure("a=2; path=/", "shop.Orders + Id=1", "payments POST /charge"), [rule])]));
        Assert.Single(Behaviour.Diff([recorded], [Behaviour.View(Failure("a=1; path=/", "shop.Orders + Id=2", "payments POST /charge"), [rule])]));
        Assert.Single(Behaviour.Diff([recorded], [Behaviour.View(Failure("a=1; path=/", "shop.Orders + Id=1", "payments POST /refund"), [rule])]));
    }
}