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

public sealed record Config(
    StartConfig Start,
    string BaseUrl,
    string ReadyPath = "/",
    int ReadyTimeoutSeconds = 60,
    string[]? Headers = null,
    DatabaseConfig[]? Databases = null,
    StartConfig? ResetDatabase = null,
    StartConfig? StartAfter = null,
    CompareOptions? Compare = null,
    StandInConfig[]? StandIns = null);

public sealed record RequestStep(
    string Id,
    string Method,
    string Path,
    Dictionary<string, string>? Form = null,
    string? AntiforgeryFrom = null,
    Dictionary<string, string>? Capture = null,
    string? Body = null,
    Dictionary<string, string>? Headers = null);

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

    public Config Config => Read<Config>("config.json");

    public RequestStep[] Requests
    {
        get
        {
            var steps = Read<RequestStep[]>("requests.json");
            if (steps.Length == 0)
            {
                throw new ToolException($"{FolderName}/requests.json has no steps; a gate with nothing to compare would always pass.");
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
