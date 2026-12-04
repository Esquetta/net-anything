using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetAnything;

public sealed record StartConfig(
    string Command,
    string[]? Args = null,
    string? WorkingDirectory = null,
    Dictionary<string, string>? Environment = null);

/// <param name="Kind">"http" for an app that answers requests; "console", "worker", "library" or "desktop" for the other kinds.</param>
/// <param name="Files">Not for http: folders whose changes after each step are compared, and put back after every run.</param>
/// <param name="StepTimeoutSeconds">Not for http: a step that takes longer fails.</param>
/// <param name="Build">Not for http: run once before the steps, its output not recorded, so that <c>dotnet run --no-build</c> prints only what the program prints.</param>
public sealed record Config(
    StartConfig? Start,
    string? BaseUrl = null,
    string ReadyPath = "/",
    int ReadyTimeoutSeconds = 60,
    string[]? Headers = null,
    DatabaseConfig[]? Databases = null,
    StartConfig? ResetDatabase = null,
    StartConfig? StartAfter = null,
    CompareOptions? Compare = null,
    StandInConfig[]? StandIns = null,
    string Kind = Config.Http,
    string[]? Files = null,
    int StepTimeoutSeconds = 60,
    StartConfig? Build = null,
    string ReadyLog = "Application started.",
    int? QuietMilliseconds = null,
    string? CompareLog = null,
    string? Assembly = null,
    string? AssemblyAfter = null,
    string? Runtime = null,
    string? RuntimeAfter = null,
    string? ReadyWindow = null)
{
    public const string Http = "http";
    public const string Console = "console";
    public const string Worker = "worker";
    public const string Library = "library";
    public const string Desktop = "desktop";

    public bool IsDesktop => Kind == Desktop;

    /// <summary>How long nothing may change before a step counts as done: 2 s for a worker, 1 s for a desktop app.</summary>
    public int Quiet => QuietMilliseconds ?? (IsDesktop ? 1000 : 2000);

    public bool IsLibrary => Kind == Library;

    public bool IsConsole => Kind == Console;

    public bool IsWorker => Kind == Worker;
}

/// <summary>An HTTP request (<see cref="Method"/>, <see cref="Path"/> and what goes with them) or one run of a console program (<see cref="Args"/>, <see cref="Stdin"/>, <see cref="Environment"/>).</summary>
public sealed record RequestStep(
    string Id,
    string? Method = null,
    string? Path = null,
    Dictionary<string, string>? Form = null,
    string? AntiforgeryFrom = null,
    Dictionary<string, string>? Capture = null,
    string? Body = null,
    Dictionary<string, string>? Headers = null,
    System.Text.Json.JsonElement[]? Args = null,
    string? Stdin = null,
    Dictionary<string, string>? Environment = null,
    StartConfig? Run = null,
    string? WaitForLog = null,
    string? New = null,
    string? Call = null,
    string? On = null,
    string? Save = null,
    string[]? Signature = null,
    string? Culture = null,
    string? Click = null,
    string? Type = null,
    string? Text = null,
    string? Select = null,
    string? Item = null,
    string? Check = null,
    string? Uncheck = null,
    string? Key = null,
    string? Menu = null,
    bool? Close = null,
    string? Window = null,
    string? Name = null,
    string? ControlType = null,
    string? WaitFor = null)
{
    /// <summary>How many desktop actions the step names; a step of a desktop app is exactly one.</summary>
    public int UiActions => new object?[] { Click, Type, Select, Check, Uncheck, Key, Menu, Close == true ? true : null }.Count(action => action is not null)
        + (Click is null && Type is null && Select is null && Check is null && Uncheck is null && (Name is not null || ControlType is not null) ? 1 : 0);

    public bool HasUiParts => UiActions > 0 || Text is not null || Item is not null || Window is not null || WaitFor is not null || Close is not null;

    /// <summary>A console run's arguments, which are text.</summary>
    public string[] ArgStrings => [.. (Args ?? []).Select(arg => arg.ValueKind == System.Text.Json.JsonValueKind.String
        ? arg.GetString()!
        : throw new ToolException($"{Workspace.FolderName}/requests.json step '{Id}': a console program's args are strings."))];

    public bool IsCall => New is not null || Call is not null;
}

/// <param name="Format">Version of the comparable form the steps are stored in; a recording in another form cannot be gated.</param>
public sealed record Recording(StepView[] Steps, int Format = 0)
{
    public const int CurrentFormat = 5;
}

public sealed record Lock(string BaseCommit, SortedDictionary<string, string> Files);

/// <summary>A problem the user can fix; reported as one line, never as a stack trace.</summary>
public class ToolException(string message) : Exception(message)
{
    /// <summary>The last lines the app printed before the failure; empty when the app was not running.</summary>
    public IReadOnlyList<string> AppOutput { get; set; } = [];
}

/// <summary>The app did not build or never answered. Told apart from other failures because probe expects it from some planted changes.</summary>
public sealed class AppStartException(string message) : ToolException(message);

/// <summary>The <c>.netanything/</c> folder of a target repo: the only place the tool reads and writes.</summary>
public sealed class Workspace(string repoDirectory)
{
    public const string FolderName = ".netanything";

    /// <summary>The files a lock covers. Editing any of them after recording invalidates the gate.</summary>
    public static readonly string[] LockedFiles = ["config.json", "requests.json", "scrub.json", "recording.json", "outgoing.json"];

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        // A misspelt key must be an error: an ignored one could silently switch a rule off.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NewLine = "\n",
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string RepoDirectory { get; } = repoDirectory;

    /// <summary>A pattern from the config (compareLog, waitForLog, readyWindow, a step's window), refused when it is not a valid regular expression.</summary>
    public static System.Text.RegularExpressions.Regex LogPattern(string pattern)
    {
        try
        {
            return new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException error)
        {
            throw new ToolException($"'{pattern}' in {FolderName}/ is not a valid regular expression: {error.Message}");
        }
    }

    public Config Config
    {
        get
        {
            var config = Read<Config>("config.json");
            if (config.Kind is not (Config.Http or Config.Console or Config.Worker or Config.Library or Config.Desktop))
            {
                throw new ToolException($"{FolderName}/config.json has kind '{config.Kind}'; it can be '{Config.Http}', '{Config.Console}', '{Config.Worker}', '{Config.Library}' or '{Config.Desktop}'.");
            }

            // A library has no start command and no address: the tool calls into the assembly the build produced.
            if (config.IsLibrary && (config.Build is null || config.Assembly is null || config.Start is not null || config.BaseUrl is not null))
            {
                throw new ToolException($"{FolderName}/config.json for a library needs a build command and an assembly (and assemblyAfter when the upgrade builds elsewhere), and has no start command or baseUrl.");
            }

            if (!config.IsLibrary && config.Start is null)
            {
                throw new ToolException($"{FolderName}/config.json needs a start command.");
            }

            if (!config.IsLibrary && (config.Assembly ?? config.AssemblyAfter ?? config.Runtime ?? config.RuntimeAfter) is not null)
            {
                throw new ToolException($"{FolderName}/config.json has assembly, assemblyAfter, runtime or runtimeAfter, which are for libraries only.");
            }

            if (config.Kind == Config.Http && config.BaseUrl is null)
            {
                throw new ToolException($"{FolderName}/config.json needs a baseUrl for an app that answers HTTP.");
            }

            if (config.IsConsole && config.BaseUrl is not null)
            {
                throw new ToolException($"{FolderName}/config.json has a baseUrl, but a console program has no address.");
            }

            if (config.Kind == Config.Http && (config.Files is not null || config.Build is not null))
            {
                throw new ToolException($"{FolderName}/config.json has files or a build command, which are for console programs and workers.");
            }

            if (!config.IsWorker && (config.CompareLog is not null || config.ReadyLog != "Application started."))
            {
                throw new ToolException($"{FolderName}/config.json has readyLog or compareLog, which are for workers only.");
            }

            if (!(config.IsWorker || config.IsDesktop) && config.QuietMilliseconds is not null)
            {
                throw new ToolException($"{FolderName}/config.json has quietMilliseconds, which is for workers and desktop apps only.");
            }

            if (!config.IsDesktop && config.ReadyWindow is not null)
            {
                throw new ToolException($"{FolderName}/config.json has readyWindow, which is for desktop apps only.");
            }

            if (config.IsDesktop && config.BaseUrl is not null)
            {
                throw new ToolException($"{FolderName}/config.json has a baseUrl, but a desktop app is driven through its windows.");
            }

            // A worker's steps are compared by what it changes. With nothing to look at, every gate would pass.
            if (config.IsWorker && config.Databases is not { Length: > 0 } && config.Files is not { Length: > 0 }
                && config.StandIns is not { Length: > 0 } && config.CompareLog is null && config.BaseUrl is null)
            {
                throw new ToolException($"{FolderName}/config.json describes a worker but nothing it changes: list its databases, the folders it writes to (files), the services it calls (standIns), or log lines to compare (compareLog).");
            }

            if (config.StepTimeoutSeconds <= 0 || config.QuietMilliseconds <= 0)
            {
                throw new ToolException($"{FolderName}/config.json has a stepTimeoutSeconds or quietMilliseconds that is not above zero.");
            }

            foreach (var pattern in new[] { config.CompareLog, config.ReadyWindow }.OfType<string>())
            {
                LogPattern(pattern);
            }

            foreach (var folder in config.Files ?? [])
            {
                // The folders are put back after every run: that must never reach outside them, or into the repo itself.
                var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(RepoDirectory, folder));
                var relative = System.IO.Path.GetRelativePath(RepoDirectory, full).Replace('\\', '/');
                // Every part is checked, in any letter case; "~" (a Windows short name such as GIT~1) and ":" (a drive
                // or an alternate stream) could name the same folders another way.
                if (System.IO.Path.IsPathRooted(folder) || relative == "." || relative.StartsWith("..", StringComparison.Ordinal)
                    || folder.IndexOfAny(['~', ':']) >= 0
                    || relative.Split('/').Any(part => part.Equals(".git", StringComparison.OrdinalIgnoreCase) || part.Equals(FolderName, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ToolException($"{FolderName}/config.json lists files '{folder}'. List folders inside the repository that the program writes to, not the repository itself, .git or {FolderName}.");
                }
            }

            return config;
        }
    }

    public RequestStep[] Requests
    {
        get
        {
            var steps = Read<RequestStep[]>("requests.json");
            if (steps.Length == 0)
            {
                throw new ToolException($"{FolderName}/requests.json has no steps; a gate with nothing to compare would always pass.");
            }

            // A step of the other kind would be half ignored: a console run has no method, a request no arguments.
            var config = Config;
            static bool IsRequest(RequestStep step) => step.Method is not null && step.Path is not null;
            static bool HasRequestParts(RequestStep step) =>
                step.Method is not null || step.Path is not null || step.Form is not null || step.AntiforgeryFrom is not null || step.Body is not null || step.Headers is not null;
            static bool HasCallParts(RequestStep step) =>
                step.New is not null || step.Call is not null || step.On is not null || step.Save is not null || step.Signature is not null || step.Culture is not null;
            foreach (var step in steps)
            {
                var problem = config.Kind switch
                {
                    Config.Library when (step.New is null) == (step.Call is null) || (step.On is not null && step.Call is null) =>
                        "a step of a library is one call: new (a constructor) or call (a method or property), with on to call it on a saved object",
                    Config.Library when HasRequestParts(step) || step.Run is not null || step.WaitForLog is not null || step.Stdin is not null || step.Environment is not null || step.Capture is not null =>
                        "a step of a library has new or call, on, args, save, signature and culture, nothing else",
                    Config.Desktop when step.UiActions != 1 =>
                        "a step of a desktop app is one action: click, type, select, check, uncheck, key, menu or close",
                    Config.Desktop when (step.Type is not null && step.Text is null) || (step.Select is not null && step.Item is null) =>
                        "type needs a text and select an item",
                    Config.Desktop when HasRequestParts(step) || HasCallParts(step) || step.Run is not null || step.Args is not null
                        || step.Stdin is not null || step.Environment is not null || step.Capture is not null || step.WaitForLog is not null =>
                        "a step of a desktop app has its action, the element (by automation id, name or controlType), window, text, item and waitFor, nothing else",
                    not Config.Desktop when step.HasUiParts =>
                        "click, type, select, check, uncheck, key, menu, close, window, name, controlType and waitFor are for steps of a desktop app",
                    not Config.Library when HasCallParts(step) =>
                        "new, call, on, save, signature and culture are for steps of a library",
                    Config.Console when HasRequestParts(step) || step.Run is not null || step.WaitForLog is not null =>
                        "a step of a console program has args, stdin, environment and capture, not a method, path, form, body, headers, run or waitForLog",
                    Config.Worker when step.Args is not null || step.Environment is not null =>
                        "a step of a worker has a run command (with its own args and environment) or a request",
                    Config.Worker when (step.Run is null) == !IsRequest(step) || (step.Run is not null && HasRequestParts(step)) =>
                        "a step of a worker has either a run command or a method and a path, not both and not neither",
                    Config.Worker when IsRequest(step) && config.BaseUrl is null =>
                        "a step of a worker that sends a request needs a baseUrl in config.json",
                    Config.Http when !IsRequest(step) || step.Args is not null || step.Stdin is not null || step.Environment is not null || step.Run is not null || step.WaitForLog is not null =>
                        "a step of an app that answers HTTP needs a method and a path, and has no args, stdin, environment, run or waitForLog",
                    _ => null,
                };
                if (problem is not null)
                {
                    throw new ToolException($"{FolderName}/requests.json step '{step.Id}': {problem}.");
                }

                foreach (var pattern in new[] { step.WaitForLog, step.Window }.OfType<string>())
                {
                    LogPattern(pattern);
                }

                if (config.IsConsole)
                {
                    _ = step.ArgStrings;
                }
            }

            if (steps.Any(step => step.Id is Response.StartStep or Response.EndStep))
            {
                throw new ToolException($"{FolderName}/requests.json must not use the step id '{Response.StartStep}' or '{Response.EndStep}'; the tool uses them for the starting data and for what a worker does while stopping.");
            }

            var duplicate = steps.GroupBy(step => step.Id).FirstOrDefault(group => group.Count() > 1);
            return duplicate is null ? steps : throw new ToolException($"{FolderName}/requests.json uses the step id '{duplicate.Key}' more than once.");
        }
    }

    public ScrubRule[] ScrubRules => Exists("scrub.json") ? Read<ScrubRule[]>("scrub.json") : [];

    public Recording Recording => Read<Recording>("recording.json") is { Format: Recording.CurrentFormat } recording
        ? recording
        : throw new ToolException($"{FolderName}/recording.json was made by another version of the tool, which compared responses differently. Record again on the original code.");

    /// <summary>Stored answers of the services the app calls; empty when the app calls none.</summary>
    public Exchange[] Outgoing => Exists("outgoing.json") ? Read<Exchange[]>("outgoing.json") : [];

    public Lock Lock => Read<Lock>("lock.json");

    public bool Exists(string file) => File.Exists(PathOf(file));

    public void Write<T>(string file, T value) => File.WriteAllText(PathOf(file), JsonSerializer.Serialize(value, Json) + "\n");

    public SortedDictionary<string, string> HashLockedFiles() =>
        new(LockedFiles.ToDictionary(file => file, Hash), StringComparer.Ordinal);

    // Line endings are normalised so that a checkout with autocrlf does not look like tampering.
    private string Hash(string file)
    {
        var text = Exists(file) ? File.ReadAllText(PathOf(file)).ReplaceLineEndings("\n") : "";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private T Read<T>(string file)
    {
        if (!Exists(file))
        {
            throw new ToolException($"{FolderName}/{file} does not exist.");
        }

        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(PathOf(file)), Json)
                ?? throw new ToolException($"{FolderName}/{file} is empty.");
        }
        catch (JsonException error)
        {
            throw new ToolException($"{FolderName}/{file} is not valid: {error.Message}");
        }
    }

    private string PathOf(string file) => Path.Combine(RepoDirectory, FolderName, file);
}
