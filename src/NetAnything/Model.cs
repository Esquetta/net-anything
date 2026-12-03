namespace NetAnything;

/// <summary>
/// One response as it came off the wire. Never written to disk: it can hold cookies and tokens. For a run of a console
/// program, <see cref="Status"/> is the exit code, <see cref="Body"/> standard output, <see cref="Stderr"/> standard
/// error (never null for a run) and <see cref="Files"/> what changed in the folders the config lists.
/// </summary>
public sealed record Response(
    string StepId,
    int Status,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<string> SetCookies,
    string? Body,
    string? BodySha256 = null,
    string? Error = null,
    IReadOnlyList<string>? Database = null,
    IReadOnlyList<string>? Outgoing = null,
    string? Stderr = null,
    IReadOnlyList<string>? Files = null)
{
    /// <summary>Id of the pseudo-step that holds the data the app starts with, before any request.</summary>
    public const string StartStep = "(start)";

    public bool IsRun => Stderr is not null;
}

/// <summary>
/// Replaces a value that changes on every run. <see cref="In"/> names where it applies: "body", "cookie", "header", "database".
/// <see cref="Steps"/> limits it to some steps. An incomparable rule blanks the whole body of the steps it names instead.
/// </summary>
public sealed record ScrubRule(
    string Why,
    string[] In,
    string Pattern,
    string Replace,
    string[]? Steps = null,
    bool Incomparable = false);

/// <summary>The scrubbed, comparable form of one response. This is what a recording stores.</summary>
public sealed record StepView(string Id, string[] Lines);

public sealed record StepDiff(string StepId, string[] Lines);

public sealed record RuleProposal(IReadOnlyList<ScrubRule> Rules, IReadOnlyList<string> UnexplainedSteps);
