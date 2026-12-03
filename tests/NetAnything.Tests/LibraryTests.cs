namespace NetAnything.Tests;

/// <summary>A library is recorded as calls into its public API, made by the call host on the library's own runtime.</summary>
public class LibraryTests
{
    private static string Library(string runtime) =>
        Path.Combine(AppContext.BaseDirectory, "fixture-library", runtime, "NetAnything.FixtureLibrary.dll").Replace("\\", "/");

    private const string Steps = """
        [
          { "id": "slug", "call": "Shop.Lib.Text.Slug", "args": ["Big Red Mug"] },
          { "id": "upper-tr", "call": "Shop.Lib.Text.Upper", "args": ["istanbul"], "culture": "tr-TR" },
          { "id": "upper", "call": "Shop.Lib.Text.Upper", "args": ["istanbul"] },
          { "id": "stamp", "call": "Shop.Lib.Text.NewStamp", "args": ["Large"] },
          { "id": "divide", "call": "Shop.Lib.Text.Divide", "args": [1, 0] },
          { "id": "parse", "call": "Shop.Lib.Text.TryParse", "args": ["42", null] },
          { "id": "count", "call": "Shop.Lib.Text.CountWordsAsync", "args": ["one two three"] },
          { "id": "shout", "call": "Shop.Lib.Text.Shout", "args": ["hey"] },
          { "id": "range", "call": "Shop.Lib.Text.Range", "args": [1500] },
          { "id": "cart", "new": "Shop.Lib.Cart", "args": ["ana"], "save": "cart" },
          { "id": "add", "on": "cart", "call": "Add", "args": ["mug", 2] },
          { "id": "add-one", "on": "cart", "call": "Add", "args": ["lamp"] },
          { "id": "items", "on": "cart", "call": "Items" },
          { "id": "remove-missing", "on": "cart", "call": "Remove", "args": ["chair"] },
          { "id": "other", "new": "Shop.Lib.Cart", "args": ["bo"], "save": "other" },
          { "id": "merge", "call": "Shop.Lib.Cart.Merge", "args": [{ "$saved": "cart" }, { "$saved": "other" }] },
          { "id": "runtime", "call": "Shop.Lib.Text.RuntimeMajor" }
        ]
        """;

    private static TargetRepo LibraryRepo(string after = "net8.0", string steps = Steps, string? config = null)
    {
        var repo = new TargetRepo();
        repo.Write(".netanything/config.json", config ?? $$"""
            {
              "kind": "library",
              "build": { "command": "dotnet", "args": ["--version"] },
              "assembly": "{{Library("net8.0")}}",
              "assemblyAfter": "{{Library(after)}}",
              "stepTimeoutSeconds": 20
            }
            """);
        repo.Write(".netanything/requests.json", steps);
        repo.Commit("a library");
        return repo;
    }

    [Fact]
    public async Task A_library_is_recorded_call_by_call_and_passes_the_gate_unchanged()
    {
        using var repo = LibraryRepo();
        var (recordExit, recordOutput) = await repo.Run("", "record");
        Assert.True(recordExit == 0, recordOutput);
        var recording = repo.Read(".netanything/recording.json");
        repo.Commit("record behaviour");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
        Assert.Contains("17/17 steps match", output);
        Assert.Contains("result: \\\"big-red-mug\\\"", recording);
        Assert.Contains("result: \\\"İSTANBUL\\\"", recording);
        Assert.Contains("result: \\\"ISTANBUL\\\"", recording);
        Assert.Contains("<GUID>", recording);
        Assert.Contains("\\\"Size\\\": \\\"Large\\\"", recording);
        Assert.Contains("exception-type: DivideByZeroException", recording);
        Assert.Contains("out value: 42", recording);
        Assert.Contains("result: 3", recording);
        Assert.Contains("stdout: HEY!", recording);
        Assert.Contains("... and 500 more", recording);
        Assert.Contains("created: Shop.Lib.Cart", recording);
        Assert.Contains("\\\"lamp\\\": 1", recording);
        Assert.Contains("exception-type: KeyNotFoundException", recording);
        // The original is called on the runtime it was built for.
        Assert.Contains("result: 8", recording);
    }

    [Fact]
    public async Task The_upgraded_library_is_called_on_its_own_runtime()
    {
        using var repo = LibraryRepo(after: "net10.0");
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("", "gate");

        // The only difference between the two builds of this library is the runtime it reports.
        Assert.Equal(1, exitCode);
        Assert.Contains("16/17 steps match", output);
        Assert.Contains("=== runtime", output);
        Assert.Contains("+result: 10", output);
    }

    [Theory]
    [InlineData("lib-result", "slug", "+result: \"big_red_mug\"")]
    [InlineData("lib-exception", "divide", "+exception-type: ArgumentException")]
    [InlineData("lib-state", "items", "\"mug\": 4")]
    public async Task Gate_fails_and_names_the_call_when_the_library_behaves_differently(string variant, string step, string expectedLine)
    {
        using var repo = LibraryRepo();
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run(variant, "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains($"=== {step}", output);
        Assert.Contains(expectedLine, output);
    }

    [Fact]
    public async Task A_call_that_fits_no_overload_is_refused_with_the_candidates()
    {
        using var repo = LibraryRepo(steps: """[ { "id": "wrong", "call": "Shop.Lib.Text.Slug", "args": [42] } ]""");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("wrong: Shop.Lib.Text.Slug: no overload takes these arguments", output);
        Assert.Contains("Slug(string title)", output);
    }

    [Fact]
    public async Task Calls_lists_the_public_api_the_way_steps_name_it()
    {
        using var repo = LibraryRepo();

        var (exitCode, output) = await repo.Run("", "calls");

        Assert.True(exitCode == 0, output);
        Assert.Contains("call    Shop.Lib.Text.Slug(string title) : string", output);
        Assert.Contains("new     Shop.Lib.Cart(string owner)", output);
        Assert.Contains("on      Shop.Lib.Cart: Add(string item, int count) : void", output);
    }

    [Theory]
    [InlineData("""{ "kind": "library", "assembly": "x.dll" }""", """[ { "id": "a", "call": "A.B" } ]""", "needs a build command and an assembly")]
    [InlineData("""{ "kind": "library", "build": { "command": "dotnet" }, "assembly": "x.dll", "start": { "command": "dotnet" } }""", """[ { "id": "a", "call": "A.B" } ]""", "no start command")]
    [InlineData(null, """[ { "id": "a", "call": "A.B", "new": "A" } ]""", "one call")]
    [InlineData(null, """[ { "id": "a", "on": "x" } ]""", "one call")]
    [InlineData(null, """[ { "id": "a", "call": "A.B", "stdin": "x" } ]""", "nothing else")]
    public async Task Record_refuses_a_library_config_or_step_of_the_wrong_shape(string? config, string steps, string named)
    {
        using var repo = LibraryRepo(steps: steps, config: config);

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains(named, output);
    }
}
