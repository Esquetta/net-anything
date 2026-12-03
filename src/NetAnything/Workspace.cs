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

/// <param name="Kind">"http" for an app that answers requests, "console" for a program whose runs are the steps.</param>
/// <param name="Files">Console only: folders whose changes after each step are compared, and put back after every run.</param>
/// <param name="StepTimeoutSeconds">Console only: a run that takes longer fails.</param>
/// <param name="Build">Console only: run once before the steps, its output not recorded, so that <c>dotnet run --no-build</c> prints only what the program prints.</param>
public sealed record Config(
    StartConfig Start,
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
    StartConfig? Build = null)
{
    public const string Http = "http";
    public const string Console = "console";

    public bool IsConsole => Kind == Console;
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
    string[]? Args = null,
    string? Stdin = null,
    Dictionary<string, string>? Environment = null);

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

    public Config Config
    {
        get
        {
            var config = Read<Config>("config.json");
            if (config.Kind is not (Config.Http or Config.Console))
            {
                throw new ToolException($"{FolderName}/config.json has kind '{config.Kind}'; it can be '{Config.Http}' or '{Config.Console}'.");
            }

            if (!config.IsConsole && config.BaseUrl is null)
            {
                throw new ToolException($"{FolderName}/config.json needs a baseUrl for an app that answers HTTP.");
            }

            if (config.IsConsole && config.BaseUrl is not null)
            {
                throw new ToolException($"{FolderName}/config.json has a baseUrl, but a console program has no address.");
            }

            if (!config.IsConsole && (config.Files is not null || config.Build is not null))
            {
                throw new ToolException($"{FolderName}/config.json has files or a build command, which are for console programs only.");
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
            var console = Config.IsConsole;
            var wrongKind = steps.FirstOrDefault(step => console
                ? step.Method is not null || step.Path is not null || step.Form is not null || step.AntiforgeryFrom is not null || step.Body is not null || step.Headers is not null
                : step.Method is null || step.Path is null || step.Args is not null || step.Stdin is not null || step.Environment is not null);
            if (wrongKind is not null)
            {
                throw new ToolException(console
                    ? $"{FolderName}/requests.json step '{wrongKind.Id}' has a method, path, form, body or headers; a step of a console program has args, stdin and environment."
                    : $"{FolderName}/requests.json step '{wrongKind.Id}' needs a method and a path, and cannot have args, stdin or environment, which are for console programs.");
            }

            if (steps.Any(step => step.Id == Response.StartStep))
            {
                throw new ToolException($"{FolderName}/requests.json must not use the step id '{Response.StartStep}'; the tool uses it for the starting data.");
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
