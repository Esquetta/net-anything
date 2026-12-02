namespace NetAnything.Tests;

/// <summary>Calls the app makes to other services are recorded once, answered from the recording afterwards, and compared.</summary>
public class OutgoingTests
{
    [Fact]
    public async Task Record_asks_the_real_service_once_and_stores_its_answers()
    {
        using var repo = new TargetRepo(withUpstream: true);
        await repo.RecordAndCommit();

        Assert.Equal(1, repo.UpstreamCalls("/rate"));
        Assert.Equal(1, repo.UpstreamCalls("/notify"));
        Assert.Contains("rate 1", repo.Read(".netanything/outgoing.json"));
        Assert.Contains("outgoing: rates GET /rate?currency=EUR authorization=present headers=x-api-key\"", repo.Read(".netanything/recording.json"));
        Assert.Contains("outgoing: rates POST /notify authorization=absent content-type=application/json body={\\\"amount\\\":34}", repo.Read(".netanything/recording.json"));
    }

    [Fact]
    public async Task Gate_passes_without_the_real_service()
    {
        using var repo = new TargetRepo(withUpstream: true);
        await repo.RecordAndCommit();
        repo.StopUpstream();

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
        Assert.Contains("10/10 steps match.", output);
    }

    [Fact]
    public async Task Gate_fails_when_the_app_sends_something_else_but_answers_the_same()
    {
        using var repo = new TargetRepo(withUpstream: true);
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("outgoing", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("9/10 steps match.", output);
        Assert.Contains("=== notify", output);
        Assert.Contains("+outgoing: rates POST /notify authorization=absent content-type=application/json body={\"amount\":35}", output);
    }

    [Fact]
    public async Task Gate_fails_when_the_app_makes_a_call_that_was_never_recorded()
    {
        using var repo = new TargetRepo(withUpstream: true);
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("outgoing-extra", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("=== rates", output);
        Assert.Contains("/rate?currency=USD authorization=present headers=x-api-key (no recorded answer)", output);
        Assert.Equal(1, repo.UpstreamCalls("/rate"));
    }

    [Fact]
    public async Task Credentials_are_never_written_to_the_committed_files()
    {
        using var repo = new TargetRepo(withUpstream: true);
        await repo.RecordAndCommit();

        var committed = repo.Read(".netanything/outgoing.json") + repo.Read(".netanything/recording.json");

        Assert.DoesNotContain("secret-token", committed);
        Assert.DoesNotContain("fixture-key", committed);
        Assert.DoesNotContain("upstream-session", committed);
    }

    [Fact]
    public async Task Record_fails_when_the_real_service_cannot_be_reached()
    {
        using var repo = new TargetRepo(withUpstream: true);
        repo.StopUpstream();

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("rates", output);
        Assert.Contains("could not be reached", output);
    }

    [Fact]
    public async Task Gate_refuses_stored_answers_edited_after_recording()
    {
        using var repo = new TargetRepo(withUpstream: true);
        await repo.RecordAndCommit();
        repo.Write(".netanything/outgoing.json", repo.Read(".netanything/outgoing.json").Replace("rate 1", "rate 2"));
        repo.Commit("change what the service answers");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("outgoing.json was changed after recording", output);
    }

    [Fact]
    public async Task Gate_fails_when_the_app_stops_sending_a_header_it_used_to_send()
    {
        using var repo = new TargetRepo(withUpstream: true);
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("outgoing-header", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("=== rates", output);
        Assert.Contains("-outgoing: rates GET /rate?currency=EUR authorization=present headers=x-api-key", output);
    }

    [Fact]
    public async Task Record_refuses_a_baseline_in_which_a_call_got_no_recorded_answer()
    {
        using var repo = new TargetRepo(withUpstream: true);
        repo.Write(".netanything/requests.json", """[ { "id": "quote", "method": "GET", "path": "/quote" } ]""");
        repo.Commit("a call whose address changes on every run");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("got no recorded answer", output);
        Assert.False(File.Exists(Path.Combine(repo.Path, ".netanything", "recording.json")));
    }

    [Fact]
    public async Task Record_refuses_a_placeholder_for_a_stand_in_that_is_not_configured()
    {
        using var repo = new TargetRepo(withUpstream: true);
        repo.Write(".netanything/config.json", repo.Read(".netanything/config.json").Replace("{standIn:rates}", "{standIn:rate}"));
        repo.Commit("misspelt stand-in");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("{standIn:rate}", output);
    }

    [Fact]
    public void Calls_made_in_a_different_order_are_a_difference()
    {
        Response Step(params string[] calls) => new("pay", 200, new Dictionary<string, string>(), [], "ok", Outgoing: calls);

        var diffs = Behaviour.Diff(
            [Behaviour.View(Step("payments POST /capture", "payments POST /confirm"), [])],
            [Behaviour.View(Step("payments POST /confirm", "payments POST /capture"), [])]);

        Assert.Single(diffs);
    }

    [Fact]
    public void A_rule_proposed_for_noise_in_the_response_does_not_hide_a_change_in_an_outgoing_call()
    {
        const string customer = "11111111-2222-3333-4444-555555555555";
        Response Step(string orderRef, string customerId) =>
            new("pay", 200, new Dictionary<string, string>(), [], $"<p>Order {orderRef}</p>", Outgoing: [$"payments POST /charge body={{\"customer\":\"{customerId}\"}}"]);
        var rules = Behaviour.ProposeRules(
            [Step("3c0b9475-0d5a-44a8-bc82-49f17d026651", customer)], [Step("1d6a27d7-b86a-48a0-bc23-ed7eaf782a2e", customer)], []).Rules.ToArray();

        var diffs = Behaviour.Diff(
            [Behaviour.View(Step("3c0b9475-0d5a-44a8-bc82-49f17d026651", customer), rules)],
            [Behaviour.View(Step("1d6a27d7-b86a-48a0-bc23-ed7eaf782a2e", "99999999-2222-3333-4444-555555555555"), rules)]);

        Assert.Single(diffs);
    }
}