using System.Text.Json;

namespace NetAnything.Tests;

/// <summary>init writes a first draft of .netanything/ from what the repository shows, without running anything.</summary>
public class InitTests
{
    private const string WebProject = """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""";

    private static TargetRepo Repo(params (string Path, string Content)[] files)
    {
        var repo = new TargetRepo();
        Directory.Delete(Path.Combine(repo.Path, ".netanything"), recursive: true);
        foreach (var (path, content) in files)
        {
            repo.Write(path, content);
        }

        repo.Commit("an app nobody has recorded yet");
        return repo;
    }

    private static JsonElement Json(TargetRepo repo, string file) => JsonDocument.Parse(repo.Read(".netanything/" + file)).RootElement;

    [Fact]
    public async Task A_web_project_gets_a_start_command_and_a_step_for_each_page_that_needs_no_value()
    {
        using var repo = Repo(
            ("src/Shop/Shop.csproj", WebProject),
            ("src/Shop/Program.cs", """
                var app = WebApplication.Create(args);
                app.MapGet("/", () => "home");
                app.MapGet("/items", () => "items");
                app.MapGet("/items/{id:int}", (int id) => "item");
                app.MapGet("/search/{term?}", (string? term) => "found");
                app.MapPost("/items", () => "added");
                app.Run();
                """),
            ("tests/Shop.Tests/Shop.Tests.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup><PackageReference Include="xunit" Version="2.9.0" /></ItemGroup></Project>"""));

        var (exitCode, output) = await repo.Run("", "init");

        Assert.True(exitCode == 0, output);
        Assert.Equal(["run", "--project", "src/Shop/Shop.csproj", "--no-launch-profile"],
            Json(repo, "config.json").GetProperty("start").GetProperty("args").EnumerateArray().Select(arg => arg.GetString()));
        Assert.Equal(["home GET /", "items GET /items", "search GET /search"],
            Json(repo, "requests.json").EnumerateArray().Select(step => $"{step.GetProperty("id").GetString()} {step.GetProperty("method").GetString()} {step.GetProperty("path").GetString()}"));
        Assert.Contains("Drafted for src/Shop/Shop.csproj, a project of kind 'http'.", output);
        Assert.Contains("note: 2 more routes take a value, a body or another method than GET.", output);

        // The draft is one the other commands read.
        var (coverageExit, coverage) = await repo.Run("", "coverage");
        Assert.True(coverageExit == 0, coverage);
        Assert.Contains("3 of 5 routes found in the source are reached by a step.", coverage);
    }

    [Theory]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""", "console", "start")]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk.Worker"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""", "worker", "start")]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>WinExe</OutputType><TargetFramework>net8.0-windows</TargetFramework><UseWPF>true</UseWPF></PropertyGroup></Project>""", "desktop", "start")]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net8.0;net10.0</TargetFrameworks><AssemblyName>Shop.Core</AssemblyName></PropertyGroup></Project>""", "library", "assembly")]
    public async Task Every_kind_of_project_gets_a_draft_of_its_own_kind(string project, string kind, string has)
    {
        using var repo = Repo(("src/Tool/Tool.csproj", project));

        var (exitCode, output) = await repo.Run("", "init");

        Assert.True(exitCode == 0, output);
        var config = Json(repo, "config.json");
        Assert.Equal(kind, config.GetProperty("kind").GetString());
        Assert.True(config.TryGetProperty(has, out _));
        Assert.Contains("src/Tool/Tool.csproj", config.GetProperty("build").GetProperty("args").EnumerateArray().Select(arg => arg.GetString()));
        Assert.NotEmpty(Json(repo, "requests.json").EnumerateArray());
        if (kind == "library")
        {
            Assert.Equal("src/Tool/bin/Release/net8.0/Shop.Core.dll", config.GetProperty("assembly").GetString());
        }

        if (kind == "desktop")
        {
            Assert.Equal("src/Tool/bin/Release/net8.0-windows/Tool.exe", config.GetProperty("start").GetProperty("command").GetString());
        }
    }

    [Fact]
    public async Task With_several_projects_nothing_is_guessed_and_they_are_listed()
    {
        using var repo = Repo(
            ("src/Core/Core.csproj", """<Project Sdk="Microsoft.NET.Sdk"></Project>"""),
            ("src/Web/Web.csproj", WebProject));

        var (exitCode, output) = await repo.Run("", "init");

        Assert.Equal(1, exitCode);
        Assert.Contains("net-anything init --project <path>\n  src/Web/Web.csproj (http)\n  src/Core/Core.csproj (library)", output.ReplaceLineEndings("\n"));
        Assert.False(Directory.Exists(Path.Combine(repo.Path, ".netanything")));

        // setup writes the rules all the same, and says how to get the draft.
        var (setupExit, setup) = await repo.Run("", "setup");
        Assert.True(setupExit == 0, setup);
        Assert.Contains("created  AGENTS.md", setup);
        Assert.Contains("no .netanything/ yet. This repository holds several projects.", setup);
        Assert.False(Directory.Exists(Path.Combine(repo.Path, ".netanything")));
    }

    [Fact]
    public async Task A_project_can_be_named_by_its_folder()
    {
        using var repo = Repo(
            ("src/Core/Core.csproj", """<Project Sdk="Microsoft.NET.Sdk"></Project>"""),
            ("src/Web/Web.csproj", WebProject));

        var (exitCode, output) = await repo.Run("", "init", "--project", "src/Core");

        Assert.True(exitCode == 0, output);
        Assert.Equal("library", Json(repo, "config.json").GetProperty("kind").GetString());

        Directory.Delete(Path.Combine(repo.Path, ".netanything"), recursive: true);
        var (missingExit, missing) = await repo.Run("", "init", "--project", "src/Nothing");
        Assert.Equal(1, missingExit);
        Assert.Contains("No project at 'src/Nothing' is tracked by git", missing);
        Assert.Contains("Found: src/Web/Web.csproj, src/Core/Core.csproj.", missing);
        Assert.False(Directory.Exists(Path.Combine(repo.Path, ".netanything")));
    }

    [Fact]
    public async Task A_draft_that_stops_at_its_length_says_how_many_pages_it_left()
    {
        var pages = string.Concat(Enumerable.Range(1, 27).Select(number => $"app.MapGet(\"/ürün/p{number}\", () => \"page\");\n"));
        using var repo = Repo(
            ("Shop.csproj", WebProject),
            ("Program.cs", "var app = WebApplication.Create(args);\n" + pages + "app.MapPost(\"/items\", () => \"added\");\napp.Run();\n"));

        var (exitCode, output) = await repo.Run("", "init", "--project", ".");

        Assert.True(exitCode == 0, output);
        Assert.Equal(25, Json(repo, "requests.json").GetArrayLength());
        // A path keeps its own letters in a file a person reads.
        Assert.Contains("\"/ürün/p1\"", repo.Read(".netanything/requests.json"));
        Assert.Contains("note: 1 more route takes a value, a body or another method than GET.", output);
        Assert.Contains("note: the draft stops at 25 steps; 2 more routes need no value and got none.", output);
    }

    [Theory]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0-windows</TargetFramework><UseWPF>true</UseWPF></PropertyGroup></Project>""", "library")]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0-windows</TargetFramework><UseWindowsForms>true</UseWindowsForms></PropertyGroup></Project>""", "desktop")]
    public async Task A_library_of_controls_is_a_library_and_a_program_with_windows_is_a_desktop_app(string project, string kind)
    {
        using var repo = Repo(("src/Tool/Tool.csproj", project), ("src/Client/Client.csproj", """<Project Sdk="Microsoft.NET.Sdk.WebAssembly"></Project>"""));

        var (exitCode, output) = await repo.Run("", "init");

        Assert.True(exitCode == 0, output);
        Assert.Equal(kind, Json(repo, "config.json").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Doctor_reads_the_draft_of_a_library_and_names_what_is_left_to_fill_in()
    {
        using var repo = Repo(("src/Core/Core.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>"""));
        await repo.Run("", "init");

        var (exitCode, output) = await repo.Run("", "doctor");

        Assert.Equal(1, exitCode);
        Assert.Contains("ok    config: builds with 'dotnet' and calls src/Core/bin/Release/net8.0/Core.dll", output);
        Assert.Contains("FAIL  requests: .netanything/requests.json still has a placeholder in angle brackets.", output);
    }

    [Fact]
    public async Task Init_never_writes_over_a_folder_that_is_there()
    {
        using var repo = new TargetRepo();
        var before = repo.Read(".netanything/config.json");

        var (exitCode, output) = await repo.Run("", "init");

        Assert.Equal(1, exitCode);
        Assert.Contains(".netanything/ is already there", output);
        Assert.Equal(before, repo.Read(".netanything/config.json"));
    }

    [Fact]
    public async Task Without_a_project_the_general_draft_is_written_and_that_is_said()
    {
        using var repo = Repo();

        var (exitCode, output) = await repo.Run("", "init");

        Assert.True(exitCode == 0, output);
        Assert.Contains("<path to the web project>", repo.Read(".netanything/config.json"));
        Assert.Contains("note: no project file tracked by git was found", output);
    }
}
