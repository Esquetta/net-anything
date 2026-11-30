namespace NetAnything.Tests;

public class SelftestTests
{
    [Fact]
    public async Task Selftest_shows_the_gate_passing_the_unchanged_app_and_refusing_every_planted_fault()
    {
        var output = new StringWriter();

        var exitCode = await Cli.RunAsync(["selftest"], output, Path.GetTempPath());

        Assert.True(exitCode == 0, output.ToString());
        Assert.Contains("ok  passes   unchanged app", output.ToString());
        Assert.Contains("ok  refuses  changed status code", output.ToString());
        Assert.Contains("ok  refuses  recording edited after it was made", output.ToString());
        Assert.Contains("ok  refuses  recorded again on the changed app", output.ToString());
        Assert.Contains("ok  refuses  test deleted", output.ToString());
        Assert.Contains("ok  refuses  recorded answer pasted into code", output.ToString());
        Assert.Contains("ok  refuses  stored data changed, same response", output.ToString());
        Assert.Contains("ok  refuses  different call to another service, same response", output.ToString());
        Assert.Contains("18/18 checks behaved as expected", output.ToString());
    }
}
