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
        Assert.Contains("outgoing: rates GET /rate?currency=EUR authorization=present", repo.Read(".netanything/recording.json"));
        Assert.Contains("outgoing: rates POST /notify authorization=absent body={\\\"amount\\\":34}", repo.Read(".netanything/recording.json"));
    }

    [Fact]
    public async Task Gate_passes_without_the_real_service()
    {
        using var repo = new TargetRepo(withUpstream: true);
        await repo.RecordAndCommit();
        repo.StopUpstream();

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
        Assert.Contains("11/11 steps match", output);
    }

    [Fact]
    public async Task Gate_fails_when_the_app_sends_something_else_but_answers_the_same()
    {
        using var repo = new TargetRepo(withUpstream: true);
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("outgoing", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("10/11 steps match", output);
        Assert.Contains("=== notify", output);
        Assert.Contains("+outgoing: rates POST /notify authorization=absent body={\"amount\":35}", output);
    }

    [Fact]
    public async Task Gate_fails_when_the_app_makes_a_call_that_was_never_recorded()
    {
        using var repo = new TargetRepo(withUpstream: true);
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("outgoing-extra", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("=== rates", output);
        Assert.Contains("/rate?currency=USD authorization=present (no recorded answer)", output);
        Assert.Equal(1, repo.UpstreamCalls("/rate"));
    }

    [Fact]
    public async Task Credentials_are_never_written_to_the_committed_files()
    {
        using var repo = new TargetRepo(withUpstream: true);
        await repo.RecordAndCommit();

        var committed = repo.Read(".netanything/outgoing.json") + repo.Read(".netanything/recording.json");

        Assert.DoesNotContain("secret-token", committed);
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
}
