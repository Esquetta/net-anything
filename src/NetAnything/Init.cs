using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NetAnything;

/// <summary>
/// Writes a first draft of <c>.netanything/</c> from what the repository shows: the kind of the project, how it is
/// started, and for an http app a step for every page that needs no value. Nothing is run, and the draft is a
/// starting point: it is read and completed before a recording is made from it.
/// </summary>
public static partial class Init
{
    public sealed record Draft(string Config, string Requests, IReadOnlyList<string> Notes);

    private sealed record Project(string Path, string Kind, string Text)
    {
        public string Folder => System.IO.Path.GetDirectoryName(Path)!.Replace('\\', '/');

        public string Name => AssemblyName().Match(Text) is { Success: true } named ? named.Groups[1].Value.Trim() : System.IO.Path.GetFileNameWithoutExtension(Path);

        // Where the build puts the program, unless the project says otherwise somewhere this does not read.
        public string Output(string extension) =>
            $"{(Folder.Length > 0 ? Folder + "/" : "")}bin/Release/{(TargetFramework().Match(Text) is { Success: true } target ? target.Groups[1].Value.Trim() : "<target framework>")}/{Name}.{extension}";
    }

    // The order in which the projects of a repository are listed.
    private static readonly string[] Kinds = [Config.Http, Config.Worker, Config.Desktop, Config.Console, Config.Library];

    public static int Run(Workspace workspace, TextWriter output, string? project)
    {
        RecordingLock.RequireRepoRoot(workspace.RepoDirectory);
        var folder = Path.Combine(workspace.RepoDirectory, Workspace.FolderName);
        if (Directory.Exists(folder))
        {
            throw new ToolException($"{Workspace.FolderName}/ is already there, and init only writes a first draft. Edit the files, or delete the folder first if it holds no recording you need.");
        }

        var draft = Make(workspace.RepoDirectory, project);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "config.json"), draft.Config + "\n");
        File.WriteAllText(Path.Combine(folder, "requests.json"), draft.Requests + "\n");
        output.WriteLine($"created  {Workspace.FolderName}/config.json");
        output.WriteLine($"created  {Workspace.FolderName}/requests.json");
        foreach (var note in draft.Notes)
        {
            output.WriteLine(note);
        }

        output.WriteLine("This is a draft made by reading the repository; nothing was run. Read both files, complete them, then run: net-anything doctor");
        return 0;
    }

    public static Draft Make(string repo, string? project)
    {
        var projects = Probe.AppFiles(repo, folder: null, "*.csproj")
            .Select(path => (Path: path, Text: File.ReadAllText(Path.Combine(repo, path))))
            .Select(file => new Project(file.Path, Kind(file.Text), file.Text))
            .Where(found => found.Kind.Length > 0)
            .OrderBy(found => Array.IndexOf(Kinds, found.Kind)).ThenBy(found => found.Path, StringComparer.Ordinal)
            .ToList();

        Project? chosen;
        if (project is not null)
        {
            var wanted = project.Replace('\\', '/').Trim('/') is var given && given == "." ? "" : given;
            chosen = projects.FirstOrDefault(found => found.Path.Equals(wanted, StringComparison.OrdinalIgnoreCase) || found.Folder.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                ?? throw new ToolException($"No project at '{project}' is tracked by git (test projects are left out). Found: {(projects.Count > 0 ? string.Join(", ", projects.Select(found => found.Path)) : "none")}.");
        }
        else if (projects.Count > 1)
        {
            // Which of them is the app to record is not something the files say.
            throw new ToolException($"This repository holds several projects. Name the one to record: net-anything init --project <path>{string.Concat(projects.Select(found => $"\n  {found.Path} ({found.Kind})"))}");
        }
        else
        {
            chosen = projects.FirstOrDefault();
        }

        if (chosen is null)
        {
            return new Draft(StarterConfig, StarterRequests,
                ["note: no project file tracked by git was found (test projects are left out), so this is the general draft for an http app."]);
        }

        var notes = new List<string> { $"Drafted for {chosen.Path}, a project of kind '{chosen.Kind}'." };

        var build = $$"""{ "command": "dotnet", "args": ["build", {{Json(chosen.Path)}}, "-c", "Release", "-v", "q", "-nologo"] }""";
        string Start(string more) => $$"""{ "command": "dotnet", "args": ["run", "--project", {{Json(chosen.Path)}}, "-c", "Release", "--no-build", "--no-launch-profile"{{more}}] }""";
        switch (chosen.Kind)
        {
            case Config.Http:
                var (steps, left, more) = Pages(repo, chosen);
                if (LegacyWeb().IsMatch(chosen.Text))
                {
                    notes.Add("note: this is a .NET Framework web project, which 'dotnet run' does not start. Replace the start command with the one that serves it (IIS Express, for example), and build it yourself before recording.");
                }

                if (left > 0)
                {
                    notes.Add($"note: {left} more {(left == 1 ? "route takes" : "routes take")} a value, a body or another method than GET. 'net-anything coverage' lists the routes no step reaches.");
                }

                if (more > 0)
                {
                    notes.Add($"note: the draft stops at {MaxSteps} steps; {more} more {(more == 1 ? "route needs" : "routes need")} no value and got none.");
                }

                notes.Add("note: point the app at a test database, never a real one (README, \"Databases\"), and add the forms, error cases and signed-in flows that matter.");
                return new Draft($$"""
                    {
                      "start": {
                        "command": "dotnet",
                        "args": ["run", "--project", {{Json(chosen.Path)}}, "--no-launch-profile"],
                        "environment": {
                          "ASPNETCORE_ENVIRONMENT": "Development",
                          "ASPNETCORE_URLS": "{baseUrl}"
                        }
                      },
                      "baseUrl": "http://127.0.0.1:5106",
                      "readyPath": "/",
                      "readyTimeoutSeconds": 300
                    }
                    """, steps, notes);
            case Config.Worker:
                notes.Add("note: fill in what the worker changes (files, databases, standIns or compareLog) and a command that gives it something to do (README, \"Worker services\").");
                return new Draft($$"""
                    {
                      "kind": "worker",
                      "build": {{build}},
                      "start": {{Start("")}},
                      "files": ["<folder the worker reads from or writes to>"],
                      "stepTimeoutSeconds": 60
                    }
                    """, """
                    [
                      { "id": "first", "run": { "command": "<command that gives the worker something to do>", "args": [] } }
                    ]
                    """, notes);
            case Config.Desktop:
                notes.Add("note: fill in the title of the main window and the automation ids of the controls to use (README, \"Desktop apps\"). Check the path of the program after the first build.");
                return new Draft($$"""
                    {
                      "kind": "desktop",
                      "build": {{build}},
                      "start": { "command": {{Json(chosen.Output("exe"))}} },
                      "readyWindow": "<title of the main window, as a regular expression>"
                    }
                    """, """
                    [
                      { "id": "first", "click": "<automation id of a button>" }
                    ]
                    """, notes);
            case Config.Console:
                notes.Add("note: add a run for everything the program is used for, and list the folders it writes to under \"files\" (README, \"Console programs\").");
                return new Draft($$"""
                    {
                      "kind": "console",
                      "build": {{build}},
                      "start": {{Start(", \"--\"")}},
                      "stepTimeoutSeconds": 60
                    }
                    """, """
                    [
                      { "id": "help", "args": ["--help"] }
                    ]
                    """, notes);
            default:
                notes.Add("note: 'net-anything calls' lists what can be called, the way a step names it. Check the path of the assembly after the first build, and add assemblyAfter when the upgrade builds elsewhere (README, \"Libraries\").");
                return new Draft($$"""
                    {
                      "kind": "library",
                      "build": {{build}},
                      "assembly": {{Json(chosen.Output("dll"))}}
                    }
                    """, """
                    [
                      { "id": "first", "call": "<Namespace.Type.Method>", "args": [] }
                    ]
                    """, notes);
        }
    }

    private const int MaxSteps = 25;

    // A draft is read by a person: a path keeps its own letters.
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Json(string value) => JsonSerializer.Serialize(value, Readable);

    // The kind a project file describes; empty for one that is no app of its own (a WebAssembly client).
    private static string Kind(string project) =>
        project.Contains("Microsoft.NET.Sdk.BlazorWebAssembly", StringComparison.OrdinalIgnoreCase) || project.Contains("Microsoft.NET.Sdk.WebAssembly", StringComparison.OrdinalIgnoreCase) ? ""
        : project.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase) || LegacyWeb().IsMatch(project) ? Config.Http
        : project.Contains("Microsoft.NET.Sdk.Worker", StringComparison.OrdinalIgnoreCase) ? Config.Worker
        // A class library of controls uses WPF too, and is called, not started.
        : WindowsProgram().IsMatch(project) || (DesktopProject().IsMatch(project) && Program().IsMatch(project)) ? Config.Desktop
        : Program().IsMatch(project) ? Config.Console
        : Config.Library;

    /// <summary>A GET step for every route of the project that needs no value, how many routes take one, and how many were left for the length of the draft.</summary>
    private static (string Steps, int Left, int More) Pages(string repo, Project project)
    {
        var routes = Routes.Find(repo, project.Folder.Length > 0 ? project.Folder : null).Routes;
        var plain = routes.Where(route => route is { Verb: null or "GET", AnyPrefix: false, Handler: null })
            .Select(route => OptionalEnd().Replace(route.Patterns[0], ""))
            .Select(path => path.Length == 0 ? "/" : path)
            .Where(path => !path.Contains('{'))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var paths = plain.Take(MaxSteps).ToList();
        if (paths.Count == 0)
        {
            return (StarterRequests, routes.Count, 0);
        }

        var ids = new HashSet<string>();
        var steps = paths.Select(path =>
        {
            var name = NotAName().Replace(path.Trim('/'), "-").Trim('-').ToLowerInvariant() is { Length: > 0 } text ? text : "home";
            var id = name;
            for (var number = 2; !ids.Add(id); number++)
            {
                id = $"{name}-{number}";
            }

            return $$"""  { "id": {{Json(id)}}, "method": "GET", "path": {{Json(path)}} }""";
        });
        return ("[\n" + string.Join(",\n", steps) + "\n]", routes.Count - routes.Count(route => route.Verb is null or "GET" && plain.Any(path => route.Serves("GET", path))), plain.Count - paths.Count);
    }

    internal const string StarterConfig = """
        {
          "start": {
            "command": "dotnet",
            "args": ["run", "--project", "<path to the web project>", "--no-launch-profile"],
            "environment": {
              "ASPNETCORE_ENVIRONMENT": "Development",
              "ASPNETCORE_URLS": "{baseUrl}"
            }
          },
          "baseUrl": "http://127.0.0.1:5106",
          "readyPath": "/",
          "readyTimeoutSeconds": 300
        }
        """;

    internal const string StarterRequests = """
        [
          { "id": "home", "method": "GET", "path": "/" }
        ]
        """;

    [GeneratedRegex(@"<AssemblyName>([^<$]+)</AssemblyName>")]
    private static partial Regex AssemblyName();

    [GeneratedRegex(@"<TargetFrameworks?>\s*([^<;$]+)")]
    private static partial Regex TargetFramework();

    [GeneratedRegex(@"<(UseWPF|UseWindowsForms)>\s*true", RegexOptions.IgnoreCase)]
    private static partial Regex DesktopProject();

    [GeneratedRegex(@"<OutputType>\s*WinExe", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsProgram();

    [GeneratedRegex(@"<OutputType>\s*Exe", RegexOptions.IgnoreCase)]
    private static partial Regex Program();

    // The project type of a web application in a project file of the .NET Framework.
    [GeneratedRegex("349c5851-65df-11da-9384-00065b846f21", RegexOptions.IgnoreCase)]
    private static partial Regex LegacyWeb();

    // {id?}, {id=5} and {*rest} at the end of a pattern may be left out of a path.
    [GeneratedRegex(@"(/\{[^}/]*(\?|=[^}/]*)\}|/\{\*[^}/]*\})+$")]
    private static partial Regex OptionalEnd();

    [GeneratedRegex("[^A-Za-z0-9]+")]
    private static partial Regex NotAName();
}
