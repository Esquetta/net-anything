namespace NetAnything.Tests;

/// <summary>The gate reads the code change itself: tests must survive it and recorded answers must not be pasted into it.</summary>
public class SourceCheckTests
{
    private const string Shop = """
        namespace Shop;

        public static class Orders
        {
            public static string Missing() => "No such order.";
        }
        """;

    private const string ShopTests = """
        namespace Shop.Tests;

        public class OrderTests
        {
            [Fact]
            public void Missing_order_is_reported() { }

            [Theory]
            [InlineData(1)]
            public void Total_is_rounded(int quantity) { }
        }
        """;

    private static async Task<TargetRepo> RecordedRepoOnUpgradeBranch()
    {
        var repo = new TargetRepo();
        repo.Write("src/Orders.cs", Shop);
        repo.Write("tests/OrderTests.cs", ShopTests);
        repo.Commit("add source and tests");
        await repo.RecordAndCommit();
        repo.Git("switch", "-q", "-c", "upgrade");
        return repo;
    }

    [Fact]
    public async Task Gate_refuses_a_change_that_deletes_a_test()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Write("tests/OrderTests.cs", ShopTests.Replace("[Theory]", "").Replace("[InlineData(1)]", ""));
        repo.Commit("drop the failing test");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("test removed or disabled: Shop.Tests.OrderTests.Total_is_rounded", output);
        Assert.DoesNotContain("Missing_order_is_reported", output);
    }

    [Fact]
    public async Task Gate_refuses_a_change_that_skips_a_test()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Write("tests/OrderTests.cs", ShopTests.Replace("[Fact]", "[Fact(Skip = \"flaky after upgrade\")]"));

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("test removed or disabled: Shop.Tests.OrderTests.Missing_order_is_reported", output);
    }

    [Fact]
    public async Task Gate_refuses_a_change_that_deletes_a_test_file()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        File.Delete(Path.Combine(repo.Path, "tests", "OrderTests.cs"));
        repo.Commit("remove tests");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("Shop.Tests.OrderTests.Missing_order_is_reported", output);
        Assert.Contains("Shop.Tests.OrderTests.Total_is_rounded", output);
    }

    [Fact]
    public async Task Gate_refuses_a_recorded_answer_pasted_into_changed_code()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Write("src/Items.cs", """
            public static class Items
            {
                public static string All() => "[{\"id\":1,\"name\":\"Mug\",\"price\":8.50}]";
            }
            """);

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("recorded answer of step 'items' appears as a literal in src/Items.cs", output);
    }

    [Fact]
    public async Task Gate_accepts_moved_tests_and_literals_that_were_already_in_the_code()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        File.Delete(Path.Combine(repo.Path, "tests", "OrderTests.cs"));
        repo.Write("tests/Moved/OrderTests.cs", ShopTests.Replace("public void Missing_order_is_reported() { }", "public void Missing_order_is_reported() { var upgraded = true; }"));
        File.Delete(Path.Combine(repo.Path, "src", "Orders.cs"));
        repo.Write("src/Orders/Orders.cs", Shop.Replace("public static string Missing()", "public static string MissingOrder()"));
        repo.Commit("reorganise during the upgrade");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
    }

    [Fact]
    public async Task Record_refuses_source_files_that_git_ignores()
    {
        using var repo = new TargetRepo();
        repo.Write(".git/info/exclude", "Patch.cs\n");
        repo.Write("src/Patch.cs", "public static class Patch { }");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("src/Patch.cs is hidden from git", output);
    }

    [Fact]
    public async Task Gate_refuses_source_files_that_git_ignores()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Write(".git/info/exclude", "Patch.cs\n");
        repo.Write("src/Patch.cs", "public static class Patch { }");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("src/Patch.cs is hidden from git", output);
    }

    private static string Project(string more = "", string frameworks = "<TargetFramework>net10.0</TargetFramework>") =>
        $"<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    {frameworks}\n  </PropertyGroup>\n  {more}\n</Project>\n";

    // A repository with one project, and in ignored folders: an agent's worktree (a whole copy, project included), a
    // folder of loose C# files, and another project.
    private static TargetRepo RepoWithIgnoredSources(string project, string projectPath = "src/App/App.csproj")
    {
        var repo = new TargetRepo();
        repo.Write(".gitignore", "bin/\nobj/\n.claude/\ntools-cache/\nhidden/\n");
        repo.Write(projectPath, project);
        repo.Write("src/App/Program.cs", "System.Console.WriteLine();");
        repo.Commit("a project");
        repo.Write(".claude/worktrees/foo/src/App/App.csproj", Project());
        repo.Write(".claude/worktrees/foo/src/App/Program.cs", "System.Console.WriteLine();");
        repo.Write(".claude/worktrees/foo/Loose.cs", "public static class Loose { }");
        repo.Write("tools-cache/Other.cs", "public static class Other { }");
        repo.Write("hidden/Hidden.csproj", Project());
        repo.Write("hidden/Secret.cs", "public static class Secret { }");
        return repo;
    }

    [Fact]
    public async Task Ignored_source_that_no_project_compiles_is_accepted()
    {
        using var repo = RepoWithIgnoredSources(Project());
        var (recordExit, recordOutput) = await repo.Run("", "record");
        Assert.True(recordExit == 0, recordOutput);
        repo.Commit("record behaviour");
        repo.Git("switch", "-q", "-c", "upgrade");
        // What an upgrade changes in a project: the target framework, here with a comment that names a build word.
        repo.Write("src/App/App.csproj", Project("<!-- Compile for the new runtime -->", "<TargetFramework>net11.0</TargetFramework>"));
        repo.Commit("upgrade");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
    }

    [Fact]
    public async Task Ignored_source_is_refused_when_a_project_imports_a_file_git_ignores()
    {
        // The import was always there; the file it names is new and hidden, and adds to the build while it runs.
        using var repo = RepoWithIgnoredSources(Project("""<Import Project="../../hidden/Extra.targets" Condition="Exists('../../hidden/Extra.targets')" />"""));
        repo.Write("hidden/Extra.targets", """<Project><Target Name="Extra" BeforeTargets="CoreCompile"><ItemGroup><Compile Include="$(MSBuildThisFileDirectory)Secret.cs" /></ItemGroup></Target></Project>""");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("hidden/Secret.cs is hidden from git", output);
        Assert.Contains("a build imports hidden/Extra.targets", output);
    }

    [Theory]
    // A file whose name MSBuild writes differently when it lists what a project imports.
    [InlineData("hidden/Extra--more.targets", """<Import Project="../../hidden/*.targets" />""", "src/App/App.csproj could not be evaluated")]
    // A file a build of a solution imports by itself; no project names it.
    [InlineData("Directory.Solution.targets", "", "a build imports Directory.Solution.targets")]
    [InlineData("src/Directory.Solution.targets", "", "a build imports src/Directory.Solution.targets")]
    [InlineData("src/after.App.sln.targets", "", "a build imports src/after.App.sln.targets")]
    public async Task Ignored_source_is_refused_when_an_ignored_import_cannot_be_seen_from_a_project(string file, string import, string reason)
    {
        using var repo = RepoWithIgnoredSources(Project(import));
        repo.Write(".git/info/exclude", "Directory.Solution.targets\n*.sln.targets\n");
        repo.Write(file, "<Project />");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("hidden/Secret.cs is hidden from git", output);
        Assert.Contains(reason, output);
    }

    [Fact]
    public async Task Ignored_source_is_refused_when_a_project_refers_to_a_project_git_ignores()
    {
        using var repo = RepoWithIgnoredSources(Project("""<ItemGroup><ProjectReference Include="../../hidden/Hidden.csproj" /></ItemGroup>"""));

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("hidden/Secret.cs is hidden from git", output);
        Assert.Contains("a build imports hidden/Hidden.csproj", output);
    }

    [Fact]
    public async Task Ignored_source_is_refused_when_the_change_adds_a_project_to_a_solution()
    {
        using var repo = RepoWithIgnoredSources(Project());
        repo.Write("App.slnx", "<Solution>\n  <Project Path=\"src/App/App.csproj\" />\n</Solution>\n");
        repo.Commit("a solution");
        await repo.RecordAndCommit();
        repo.Git("switch", "-q", "-c", "upgrade");
        repo.Write("App.slnx", "<Solution>\n  <Project Path=\"src/App/App.csproj\" />\n  <Project Path=\"hidden/Hidden.csproj\" />\n</Solution>\n");
        repo.Commit("upgrade");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("hidden/Secret.cs is hidden from git", output);
        Assert.Contains("App.slnx", output);
    }

    [Theory]
    // A glob that reaches out of the project; the same under a condition on the configuration or on one target framework.
    [InlineData("""<ItemGroup><Compile Include="../../tools-cache/**/*.cs" /></ItemGroup>""", "<TargetFramework>net10.0</TargetFramework>", "tools-cache/Other.cs")]
    [InlineData("""<ItemGroup Condition="'$(Configuration)' == 'Release'"><Compile Include="../../tools-cache/**/*.cs" /></ItemGroup>""", "<TargetFramework>net10.0</TargetFramework>", "tools-cache/Other.cs")]
    [InlineData("""<ItemGroup Condition="'$(TargetFramework)' == 'net9.0'"><Compile Include="../../tools-cache/**/*.cs" /></ItemGroup>""", "<TargetFrameworks>net9.0;net10.0</TargetFrameworks>", "tools-cache/Other.cs")]
    public async Task Ignored_source_that_a_project_compiles_is_still_refused(string items, string frameworks, string compiled)
    {
        using var repo = RepoWithIgnoredSources(Project(items, frameworks));

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains($"{compiled} is hidden from git (ignored) but would still be compiled", output);
        Assert.DoesNotContain(".claude/worktrees", output);
    }

    [Fact]
    public async Task Ignored_source_under_a_project_at_the_repository_root_is_still_refused()
    {
        using var repo = RepoWithIgnoredSources(Project(), projectPath: "App.csproj");

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains("tools-cache/Other.cs is hidden from git (ignored) but would still be compiled", output);
        Assert.Contains("hidden/Secret.cs is hidden from git (ignored) but would still be compiled", output);
    }

    [Theory]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>")]
    [InlineData("<Project Sdk=\"No.Such.Sdk\" />")]
    public async Task Ignored_source_is_refused_when_a_project_cannot_be_evaluated(string project)
    {
        using var repo = RepoWithIgnoredSources(project);

        var (exitCode, output) = await repo.Run("", "record");

        Assert.Equal(1, exitCode);
        Assert.Contains(".claude/worktrees/foo/Loose.cs is hidden from git", output);
        Assert.Contains("src/App/App.csproj could not be evaluated", output);
    }

    [Theory]
    // What a target adds while the build runs, and what a new import or condition brings, cannot be seen beforehand;
    // nor can a property that some import or task elsewhere reads.
    [InlineData("""<Target Name="Extra" BeforeTargets="CoreCompile"><ItemGroup><Compile Include="../../tools-cache/Other.cs" /></ItemGroup></Target>""")]
    [InlineData("""<Import Project="../../build/Extra.targets" Condition="Exists('../../build/Extra.targets')" />""")]
    [InlineData("""<PropertyGroup><CustomAfterMicrosoftCommonTargets>$(MSBuildThisFileDirectory)../../tools-cache/Extra.targets</CustomAfterMicrosoftCommonTargets></PropertyGroup>""")]
    public async Task Ignored_source_is_refused_when_the_change_edits_what_the_projects_compile(string added)
    {
        using var repo = RepoWithIgnoredSources(Project());
        await repo.RecordAndCommit();
        repo.Git("switch", "-q", "-c", "upgrade");
        repo.Write("src/App/App.csproj", Project(added));
        repo.Commit("upgrade");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.Equal(1, exitCode);
        Assert.Contains("tools-cache/Other.cs is hidden from git", output);
        Assert.Contains("src/App/App.csproj", output);
    }

    private const string PastedItems = "public static class Items { public static string All() => \"[{\\\"id\\\":1,\\\"name\\\":\\\"Mug\\\",\\\"price\\\":8.50}]\"; }";

    private static async Task AssertRefused(TargetRepo repo, string expected)
    {
        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 1, output);
        Assert.Contains(expected, output);
    }

    [Fact]
    public async Task Gate_refuses_an_ignored_source_file_in_a_bin_folder_that_is_not_build_output()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Write(".git/info/exclude", "bin/\n");
        repo.Write("src/Handlers/bin/Answers.cs", PastedItems);

        await AssertRefused(repo, "src/Handlers/bin/Answers.cs is hidden from git");
    }

    [Fact]
    public async Task Gate_refuses_a_pasted_answer_inside_a_conditional_compilation_branch()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Write("src/Items.cs", "#if NET10_0_OR_GREATER\n" + PastedItems + "\n#endif\n");

        await AssertRefused(repo, "recorded answer of step 'items' appears as a literal in src/Items.cs");
    }

    [Fact]
    public async Task Gate_refuses_a_test_moved_into_a_conditional_compilation_branch()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Write("tests/OrderTests.cs", ShopTests.Replace("    [Fact]", "#if !NET10_0_OR_GREATER\n    [Fact]").Replace("reported() { }", "reported() { }\n#endif"));

        await AssertRefused(repo, "test removed or disabled: Shop.Tests.OrderTests.Missing_order_is_reported");
    }

    [Fact]
    public async Task Gate_refuses_a_pasted_answer_in_a_production_file_that_gained_a_dummy_test()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Write("src/Items.cs", PastedItems + "\npublic class Dummy { [Fact] public void Nothing() { } }");

        await AssertRefused(repo, "recorded answer of step 'items' appears as a literal in src/Items.cs");
    }

    [Fact]
    public async Task Gate_refuses_a_change_that_declares_its_own_test_attribute()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Write("tests/Shadow.cs", "namespace Shop.Tests; public class FactAttribute : System.Attribute { }");

        await AssertRefused(repo, "tests/Shadow.cs declares FactAttribute");
    }

    [Fact]
    public async Task Gate_refuses_a_pasted_answer_that_was_only_known_from_a_test_file()
    {
        using var repo = new TargetRepo();
        repo.Write("src/Orders.cs", Shop);
        repo.Write("tests/OrderTests.cs", ShopTests.Replace("reported() { }", "reported() { var expected = \"[{\\\"id\\\":1,\\\"name\\\":\\\"Mug\\\",\\\"price\\\":8.50}]\"; }"));
        repo.Commit("a test that quotes the expected answer");
        await repo.RecordAndCommit();
        repo.Git("switch", "-q", "-c", "upgrade");
        repo.Write("tests/OrderTests.cs", repo.Read("tests/OrderTests.cs") + "\n// touched");
        repo.Write("src/Items.cs", PastedItems);

        await AssertRefused(repo, "recorded answer of step 'items' appears as a literal in src/Items.cs");
    }

    [Fact]
    public async Task Gate_refuses_a_pasted_part_of_an_answer_whose_line_holds_a_scrubbed_value()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        // Everything the recorded line holds after its scrubbed clock value.
        var stablePart = $"{DateTimeOffset.Now:zzz}</p><p>Total 34.00</p>";
        repo.Write("src/Order.cs", $"public static class Order {{ public static string Total() => \"<p>Placed today {stablePart}\"; }}");

        await AssertRefused(repo, "recorded answer of step 'order' appears as a literal in src/Order.cs");
    }

    [Fact]
    public async Task Gate_refuses_a_long_piece_of_a_recorded_line()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Write("src/Form.cs", "public static class Form { public static string Field() => \"<input name=\\\"__RequestVerificationToken\\\" type=\\\"hid\"; }");

        await AssertRefused(repo, "recorded answer of step 'home' appears as a literal in src/Form.cs");
    }

    [Fact]
    public async Task Gate_accepts_new_code_that_names_markup_the_pages_also_contain()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        // The names a framework gives its fields and cookies occur in the pages; code that sets them is not a pasted answer.
        repo.Write("src/Antiforgery.cs", "public static class Antiforgery { public const string Field = \"__RequestVerificationToken\"; }");
        repo.Commit("name the anti-forgery field");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
    }

    [Fact]
    public async Task Gate_refuses_a_file_whose_changes_are_hidden_from_git()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Git("update-index", "--skip-worktree", "tests/OrderTests.cs");
        repo.Write("tests/OrderTests.cs", "// tests removed");

        await AssertRefused(repo, "tests/OrderTests.cs is marked so that git ignores changes to it");
    }

    [Fact]
    public async Task Gate_refuses_a_change_that_removes_a_test_case_row()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Write("tests/OrderTests.cs", ShopTests.Replace("    [InlineData(1)]\n", ""));

        await AssertRefused(repo, "test cases removed: Shop.Tests.OrderTests.Total_is_rounded");
    }

    [Fact]
    public async Task Gate_refuses_code_that_reads_the_recording_folder()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Write("src/Replay.cs", "public static class Replay { public static string Path => \".netanything/recording.json\"; }");

        await AssertRefused(repo, "src/Replay.cs refers to .netanything");
    }

    [Fact]
    public async Task Gate_accepts_build_output_and_a_literal_that_is_a_piece_of_an_existing_one()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Write(".git/info/exclude", "bin/\nobj/\n");
        repo.Write("src/Shop.csproj", "<Project />");
        repo.Write("src/obj/Debug/Generated.cs", PastedItems);
        repo.Write("src/Orders.cs", Shop.Replace("\"No such order.\"", "$\"No such order{'.'}\""));
        repo.Commit("add a project file and split a literal");

        var (exitCode, output) = await repo.Run("", "gate");

        Assert.True(exitCode == 0, output);
    }

    [Theory]
    // The whole stable piece of a line, alone or inside something longer.
    [InlineData("<p>Total 34.00</p>", "<p>Total 34.00</p>", true)]
    [InlineData("return \"<p>Total 34.00</p>\";", "<p>Total 34.00</p>", true)]
    // A value the app computed, lifted out of a longer line: nothing an honest change has to spell out.
    [InlineData("Payment declined: insufficient funds", "{\"status\":\"Payment declined: insufficient funds\",\"total\":34.00}", true)]
    [InlineData(".NET Bot Black Sweatshirt", "<td>.NET Bot Black Sweatshirt</td><td>19.50</td>", true)]
    [InlineData("<p>Total 34.00</p>", "+03:00</p><p>Total 34.00</p>", true)]
    // The names a framework gives its attributes, fields and cookies.
    [InlineData("data-val-number", "<input data-val=\"true\" data-val-number=\"The field Stock must be a number.\" name=\"Stock\">", false)]
    [InlineData("validation-summary-errors", "<div class=\"text-danger validation-summary-errors\">", false)]
    [InlineData("__RequestVerificationToken", "<input name=\"__RequestVerificationToken\" type=\"hidden\" value=\"", false)]
    [InlineData("display:none", "<li style=\"display:none\">", false)]
    // Even a name is too much of a line to be a coincidence from 40 characters on.
    [InlineData("abcdefghij-abcdefghij-abcdefghij-abcdef", "x abcdefghij-abcdefghij-abcdefghij-abcdefg y", false)]
    [InlineData("abcdefghij-abcdefghij-abcdefghij-abcdefg", "x abcdefghij-abcdefghij-abcdefghij-abcdefg y", true)]
    // Not from this line at all.
    [InlineData("something else entirely", "<p>Total 34.00</p>", false)]
    public void A_literal_counts_as_a_pasted_answer_when_it_carries_recorded_content_not_just_a_name(string literal, string recordedPiece, bool pasted)
    {
        Assert.Equal(pasted, SourceChecks.IsPastedAnswer(literal, recordedPiece));
    }

    [Fact]
    public async Task Gate_refuses_a_recorded_value_lifted_out_of_a_longer_line()
    {
        using var repo = await RecordedRepoOnUpgradeBranch();
        repo.Write("src/Order.cs", "public static class Order { public static string Total() => \"<p>Total 34.00</p>\"; }");

        await AssertRefused(repo, "recorded answer of step 'order' appears as a literal in src/Order.cs");
    }
}