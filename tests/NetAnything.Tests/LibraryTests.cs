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
          { "id": "origin", "call": "Shop.Lib.Text.Origin" },
          { "id": "lazy", "call": "Shop.Lib.Text.Lazy" },
          { "id": "raw", "call": "Shop.Lib.Text.Raw" },
          { "id": "read-input", "call": "Shop.Lib.Text.ReadInput" },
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
        Assert.Contains("21/21 steps match", output);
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
        // Public fields are part of a value; an error while reading a sequence is the call's own exception; what the
        // library wrote straight to standard output is kept; a library reading the console reads nothing.
        Assert.Contains("result:   \\\"Y\\\": 0", recording);
        Assert.Contains("exception-type: InvalidOperationException", recording);
        Assert.Contains("stdout: raw line", recording);
        Assert.Contains("result: \\\"<end of input>\\\"", recording);
        Assert.Contains("... and 500 more, sha256 ", recording);
    }

    [Fact]
    public async Task A_package_newer_than_the_runtime_carries_is_one_copy_for_the_library_and_the_call()
    {
        // On .NET 8 the fixture refers to a System.Text.Json package newer than the runtime's own. An app has one copy
        // of it, the newer; two would turn the argument into a foreign type and miss the library's [JsonIgnore].
        using var repo = LibraryRepo(after: "net10.0", steps: """[ { "id": "plan", "call": "Shop.Lib.Text.PlanFrom", "args": [{ "item": "mug", "count": 2 }] } ]""");
        var (recordExit, recordOutput) = await repo.Run("", "record");
        Assert.True(recordExit == 0, recordOutput);
        var recording = repo.Read(".netanything/recording.json");
        repo.Commit("record behaviour");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.Contains("\\\"item\\\": \\\"mug\\\"", recording);
        Assert.DoesNotContain("ValueKind", recording);
        Assert.DoesNotContain("Confirmed", recording);
        Assert.True(exitCode == 0, output);
    }

    [Fact]
    public async Task The_upgraded_library_is_called_on_its_own_runtime()
    {
        using var repo = LibraryRepo(after: "net10.0");
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("", "gate");

        // The only difference between the two builds of this library is the runtime it reports.
        Assert.Equal(1, exitCode);
        Assert.Contains("20/21 steps match", output);
        Assert.Contains("=== runtime", output);
        Assert.Contains("+result: 10", output);
    }

    [Theory]
    [InlineData("lib-result", "slug", "+result: \"big_red_mug\"")]
    [InlineData("lib-exception", "divide", "+exception-type: ArgumentException")]
    [InlineData("lib-state", "items", "\"mug\": 4")]
    [InlineData("lib-field", "origin", "+result:   \"Y\": 1")]
    [InlineData("lib-lazy", "lazy", "+exception-type: ArgumentException")]
    [InlineData("lib-tail", "range", "+... and 500 more, sha256 ")]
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
    public async Task A_result_that_cannot_be_written_fails_the_step_instead_of_comparing_a_placeholder()
    {
        using var repo = LibraryRepo(steps: """[ { "id": "fragile", "call": "Shop.Lib.Text.Fragile" } ]""");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("fragile: the result could not be written as JSON (InvalidOperationException", output);
    }

    [Theory]
    [InlineData("""{ "id": "s", "call": "Shop.Lib.Text.Upper", "args": ["x"], "culture": "en-XX" }""", "no culture 'en-XX'")]
    [InlineData("""{ "id": "s", "call": "Shop.Lib.Text.Where", "args": [{ "X": 1, "Z": 2 }] }""", "no overload takes these arguments")]
    [InlineData("""{ "id": "s", "call": "Shop.Lib.Text.Mixed" }""", "item 1101 of the result could not be written as JSON")]
    public async Task A_call_that_cannot_be_made_or_written_fails_the_step(string step, string named)
    {
        using var repo = LibraryRepo(steps: $"[ {step} ]");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains(named, output);
    }

    [Fact]
    public async Task An_enum_default_and_output_without_a_line_end_are_handled()
    {
        using var repo = LibraryRepo(steps: """
            [
              { "id": "pick", "call": "Shop.Lib.Text.Pick" },
              { "id": "partial", "call": "Shop.Lib.Text.Partial" },
              { "id": "after", "call": "Shop.Lib.Text.Slug", "args": ["a b"] }
            ]
            """);

        var (exitCode, output) = await repo.Run("", "record");

        Assert.True(exitCode == 0, output);
        var recording = repo.Read(".netanything/recording.json");
        Assert.Contains("result: \\\"Large\\\"", recording);
        Assert.Contains("stdout: no line end", recording);
        Assert.Contains("result: \\\"a-b\\\"", recording);
    }

    [Fact]
    public async Task A_call_that_never_returns_fails_after_its_time_limit()
    {
        var config = $$"""
            {
              "kind": "library",
              "build": { "command": "dotnet", "args": ["--version"] },
              "assembly": "{{Library("net8.0")}}",
              "stepTimeoutSeconds": 3
            }
            """;
        using var repo = LibraryRepo(steps: """[ { "id": "hang", "call": "Shop.Lib.Text.Hang" }, { "id": "after", "call": "Shop.Lib.Text.Slug", "args": ["a b"] } ]""", config: config);

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("hang: the call did not return within 3 seconds", output);
        Assert.Contains("after: not run: the call host stopped at an earlier step", output);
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
    public async Task Optional_parameters_may_be_left_out_and_a_signature_picks_between_overloads()
    {
        using var repo = LibraryRepo(steps: """
            [
              { "id": "greet", "call": "Shop.Lib.Text.Greet", "args": ["ana"] },
              { "id": "greet-hi", "call": "Shop.Lib.Text.Greet", "args": ["ana", "Hi"] },
              { "id": "greet-signed", "call": "Shop.Lib.Text.Greet", "args": ["bo"], "signature": ["string", "string"] },
              { "id": "nullable", "call": "Shop.Lib.Text.Kind", "args": [3], "signature": ["Nullable<int>"] },
              { "id": "plain", "call": "Shop.Lib.Text.Kind", "args": [3], "signature": ["int"] }
            ]
            """);

        var (exitCode, output) = await repo.Run("", "record");

        Assert.True(exitCode == 0, output);
        var recording = repo.Read(".netanything/recording.json");
        Assert.Contains("result: \\\"Hello, ana\\\"", recording);
        Assert.Contains("result: \\\"Hi, ana\\\"", recording);
        Assert.Contains("result: \\\"Hello, bo\\\"", recording);
        Assert.Contains("result: \\\"nullable 3\\\"", recording);
        Assert.Contains("result: \\\"int 3\\\"", recording);
    }

    [Fact]
    public async Task Arguments_that_fit_two_overloads_are_refused_until_a_signature_picks_one()
    {
        using var repo = LibraryRepo(steps: """[ { "id": "kind", "call": "Shop.Lib.Text.Kind", "args": [3] } ]""");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("fit more than one overload; add a signature", output);
        Assert.Contains("Kind(Nullable<int> count)", output);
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
