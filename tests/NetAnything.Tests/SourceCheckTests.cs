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
}
