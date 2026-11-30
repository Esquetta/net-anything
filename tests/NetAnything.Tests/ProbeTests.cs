using System.Text.RegularExpressions;

namespace NetAnything.Tests;

/// <summary>
/// probe plants small changes in a copy of the app and reports which ones the recorded requests notice.
/// It needs an app whose behaviour comes from source in the repo, so this test builds a real one.
/// </summary>
public class ProbeTests
{
    private const string Program = """
        var app = WebApplication.Create(args);
        app.MapGet("/price/{quantity:int}", (int quantity) => Shop.Price(quantity));
        app.Run();

        public static class Shop
        {
            public static string Price(int quantity)
            {
                var total = quantity * 8;
                if (quantity > 10)
                {
                    total = total - 5;
                }

                Console.WriteLine("priced");
                return total.ToString();
            }

            // No recorded request reaches this.
            public static int NeverCalled(int value)
            {
                return value + 1;
            }
        }
        """;

    private static TargetRepo RepoWithRealApp()
    {
        var repo = new TargetRepo();
        repo.Write("app/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);
        repo.Write("app/Program.cs", Program);
        repo.Write(".gitignore", "bin/\nobj/\n");
        repo.Write("tests/Helpers/Helpers.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" Version=\"2.9.3\" /></ItemGroup></Project>");
        repo.Write("tests/Helpers/Numbers.cs", "public static class Numbers { public static int Next(int number) { return number + 1; } }");
        repo.Write(".netanything/config.json", $$"""
            {
              "start": { "command": "dotnet", "args": ["run", "--project", "app", "--no-launch-profile", "--", "--urls", "{baseUrl}"] },
              "baseUrl": "{{repo.BaseUrl}}",
              "readyPath": "/price/1",
              "readyTimeoutSeconds": 180
            }
            """);
        repo.Write(".netanything/requests.json", """[ { "id": "price-of-three", "method": "GET", "path": "/price/3" } ]""");
        repo.Commit("a real app");
        return repo;
    }

    [Fact]
    public async Task Probe_reports_which_planted_changes_the_recorded_requests_notice_and_leaves_the_code_alone()
    {
        using var repo = RepoWithRealApp();
        await repo.RecordAndCommit();
        var codeBefore = repo.Read("app/Program.cs");

        var (exitCode, output) = await repo.Run("", "probe", "--max", "50");

        Assert.True(exitCode == 0, output);
        // The request asks for the price of three: it sees the unit price, not the discount rule or the unused method.
        Assert.Matches(@"caught\s+app/Program\.cs:9\s+8 → 9", output);
        Assert.Matches(@"MISSED\s+app/Program\.cs:10\s+> → >=", output);
        Assert.Matches(@"MISSED\s+app/Program\.cs:22\s+\+ → -", output);
        // Removing a log line cannot change behaviour, and a test project is not part of the app.
        Assert.DoesNotContain("Console.WriteLine", output);
        Assert.DoesNotContain("tests/Helpers", output);
        var summary = Regex.Match(output, @"Caught (\d+) of (\d+) planted changes");
        Assert.True(summary.Success, output);
        Assert.True(int.Parse(summary.Groups[1].Value) < int.Parse(summary.Groups[2].Value), output);

        Assert.Equal(codeBefore, repo.Read("app/Program.cs"));
        Assert.Equal("", repo.GitOutput("status", "--porcelain"));
        Assert.Single(repo.GitOutput("worktree", "list").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task Probe_stops_when_the_unchanged_copy_does_not_pass_the_gate()
    {
        using var repo = RepoWithRealApp();
        await repo.RecordAndCommit();
        repo.Write("app/Program.cs", Program.Replace("quantity * 8", "quantity * 80"));
        repo.Commit("change the price");

        var (exitCode, output) = await repo.Run("", "probe");

        Assert.Equal(1, exitCode);
        Assert.Contains("does not pass the gate", output);
        Assert.DoesNotContain("MISSED", output);
    }

    [Fact]
    public async Task Probe_refuses_a_start_command_that_points_into_the_working_tree()
    {
        using var repo = RepoWithRealApp();
        repo.Write(".netanything/config.json", repo.Read(".netanything/config.json").Replace("\"--project\", \"app\"", $"\"--project\", \"{repo.Path.Replace("\\", "/")}/app\""));
        repo.Commit("absolute project path");
        await repo.RecordAndCommit();

        var (exitCode, output) = await repo.Run("", "probe");

        Assert.Equal(1, exitCode);
        Assert.Contains("absolute path", output);
    }
}