namespace NetAnything;

/// <summary>One response as it came off the wire. Never written to disk: it can hold cookies and tokens.</summary>
public sealed record Response(
    string StepId,
    int Status,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<string> SetCookies,
    string? Body,
    string? BodySha256 = null,
    string? Error = null);

/// <summary>
/// Replaces a value that changes on every run. <see cref="In"/> names where it applies: "body", "cookie", "header".
/// An incomparable rule blanks the whole body of one step instead.
/// </summary>
public sealed record ScrubRule(
    string Why,
    string[] In,
    string Pattern,
    string Replace,
    string? Step = null,
    bool Incomparable = false);

/// <summary>The scrubbed, comparable form of one response. This is what a recording stores.</summary>
public sealed record StepView(string Id, string[] Lines);

public sealed record StepDiff(string StepId, string[] Lines);

public sealed record RuleProposal(IReadOnlyList<ScrubRule> Rules, IReadOnlyList<string> UnexplainedSteps);
