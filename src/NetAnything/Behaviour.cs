using System.Globalization;
using System.Text.RegularExpressions;

namespace NetAnything;

/// <summary>Turns responses into comparable views, compares them, and explains run-to-run noise.</summary>
public static partial class Behaviour
{
    private const string ErrorPrefix = "ERROR ";

    public static StepView View(Response response, IReadOnlyList<ScrubRule> rules)
    {
        if (response.Error is not null)
        {
            return new StepView(response.StepId, [ErrorPrefix + response.Error]);
        }

        string Scrub(string text, string where) => rules
            .Where(rule => !rule.Incomparable && rule.In.Contains(where) && (rule.Step is null || rule.Step == response.StepId))
            .Aggregate(text, (current, rule) => Regex.Replace(current, rule.Pattern, rule.Replace));

        var lines = new List<string> { $"status: {response.Status}" };
        lines.AddRange(response.Headers.OrderBy(h => h.Key, StringComparer.Ordinal).Select(h => $"{h.Key}: {Scrub(h.Value, "header")}"));
        lines.AddRange(response.SetCookies.Select(c => "set-cookie: " + Scrub(c, "cookie")).Order(StringComparer.Ordinal));

        var incomparable = rules.FirstOrDefault(rule => rule.Incomparable && rule.Step == response.StepId);
        if (response.Status >= 500)
        {
            // Errors are compared by type; the message and the stack trace are not behaviour.
            var type = ExceptionType().Match(response.Body ?? "");
            lines.Add(type.Success ? $"exception-type: {type.Groups[1].Value}" : "exception-type: unknown");
        }
        else if (incomparable is not null)
        {
            lines.Add($"body: <INCOMPARABLE: {incomparable.Why}>");
        }
        else if (response.BodySha256 is not null)
        {
            lines.Add($"body-sha256: {response.BodySha256}");
        }
        else
        {
            lines.AddRange(Scrub(response.Body ?? "", "body").ReplaceLineEndings("\n").Split('\n'));
        }

        return new StepView(response.StepId, [.. lines]);
    }

    /// <summary>Returns one entry per step that differs. A step that could not run or is missing always differs.</summary>
    public static IReadOnlyList<StepDiff> Diff(IReadOnlyList<StepView> recorded, IReadOnlyList<StepView> current)
    {
        var currentById = current.ToDictionary(step => step.Id);
        var diffs = new List<StepDiff>();
        foreach (var expected in recorded)
        {
            if (!currentById.Remove(expected.Id, out var actual))
            {
                diffs.Add(new StepDiff(expected.Id, ["step is missing from this run"]));
                continue;
            }

            var failed = expected.Lines.Concat(actual.Lines).Any(line => line.StartsWith(ErrorPrefix, StringComparison.Ordinal));
            if (failed || !expected.Lines.SequenceEqual(actual.Lines))
            {
                diffs.Add(new StepDiff(expected.Id, ChangedLines(expected.Lines, actual.Lines)));
            }
        }

        diffs.AddRange(currentById.Keys.Select(id => new StepDiff(id, ["step is not in the recording"])));
        return diffs;
    }

    /// <summary>
    /// Finds catalogue rules that explain the differences between two runs of the same unchanged app.
    /// A rule is proposed only when it removes a difference, or when it guards against noise that
    /// two runs made seconds apart cannot show (see <see cref="CatalogueRule.AlsoWhen"/>).
    /// </summary>
    public static RuleProposal ProposeRules(IReadOnlyList<Response> first, IReadOnlyList<Response> second, IReadOnlyList<ScrubRule> existing)
    {
        var rules = existing.ToList();
        var proposed = new List<ScrubRule>();

        int Differences() => Views(first, rules).Zip(Views(second, rules), (a, b) => DifferingCharacters(a.Lines, b.Lines)).Sum();

        foreach (var candidate in Catalogue)
        {
            var before = Differences();
            rules.Add(candidate.Rule);
            var present = candidate.AlsoWhen is not null && first.Concat(second).Any(response => candidate.AlsoWhen(candidate.Rule, response));
            if (Differences() < before || present)
            {
                proposed.Add(candidate.Rule);
            }
            else
            {
                rules.RemoveAt(rules.Count - 1);
            }
        }

        var unexplained = Diff(Views(first, rules), Views(second, rules)).Select(diff => diff.StepId).ToList();
        return new RuleProposal(proposed, unexplained);
    }

    public static IReadOnlyList<StepView> Views(IReadOnlyList<Response> responses, IReadOnlyList<ScrubRule> rules) =>
        [.. responses.Select(response => View(response, rules))];

    private static bool Matches(ScrubRule rule, Response response) =>
        (rule.In.Contains("cookie") && response.SetCookies.Any(cookie => Regex.IsMatch(cookie, rule.Pattern)))
        || (rule.In.Contains("body") && response.Body is not null && Regex.IsMatch(response.Body, rule.Pattern));

    // How much of two views differs, so that a rule fixing one of two noisy values on a line still counts as progress.
    private static int DifferingCharacters(string[] first, string[] second)
    {
        if (first.Length != second.Length)
        {
            return first.Concat(second).Sum(line => line.Length + 1);
        }

        return first.Zip(second, (a, b) =>
        {
            var shortest = Math.Min(a.Length, b.Length);
            var prefix = 0;
            while (prefix < shortest && a[prefix] == b[prefix]) prefix++;
            var suffix = 0;
            while (suffix < shortest - prefix && a[^(suffix + 1)] == b[^(suffix + 1)]) suffix++;
            return a.Length + b.Length - 2 * (prefix + suffix);
        }).Sum();
    }

    private static string[] ChangedLines(string[] expected, string[] actual)
    {
        var removed = expected.Except(actual).Select(line => "-" + line);
        var added = actual.Except(expected).Select(line => "+" + line);
        string[] changed = [.. removed, .. added];
        return changed.Length > 0 ? changed : [.. expected.Select(line => " " + line)];
    }

    // Developer exception page ("<div class="titleerror">Type: message</div>") or a plain-text dump ("Namespace.Type: message").
    [GeneratedRegex(@"(?:class=""titleerror"">\s*|^)(?:[\w.]+\.)?(\w+(?:Exception|Error)):", RegexOptions.Multiline)]
    private static partial Regex ExceptionType();

// Two runs seconds apart can render the same clock value; a value within a day of now is still the clock.
    private static bool ShowsTheClock(ScrubRule rule, Response response) =>
        response.Body is not null && Regex.Matches(response.Body, rule.Pattern).Any(match =>
            DateTimeOffset.TryParse(System.Net.WebUtility.HtmlDecode(match.Value), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var value)
            && (DateTimeOffset.Now - value).Duration() < TimeSpan.FromDays(1));

    /// <param name="AlsoWhen">Proposes the rule even though the two runs agree, for noise they cannot show.</param>
    private sealed record CatalogueRule(ScrubRule Rule, Func<ScrubRule, Response, bool>? AlsoWhen = null);

    private static readonly CatalogueRule[] Catalogue =
    [
        new(new ScrubRule("Anti-forgery token in a form: random per response.", ["body"],
            @"(name=""__RequestVerificationToken""[^>]*value="")[^""]+", "${1}<TOKEN>")),
        new(new ScrubRule("Anti-forgery cookie name ends in a hash of the app's folder path.", ["cookie"],
            @"^\.AspNetCore\.Antiforgery\.[\w-]+", ".AspNetCore.Antiforgery.<APP-PATH-HASH>"), Matches),
        new(new ScrubRule("Data-protected cookie value: random per response, key ring per machine.", ["cookie"],
            @"^([^=]+)=CfDJ8[\w-]+", "${1}=<PROTECTED>")),
        new(new ScrubRule("Cookie expiry is relative to the current date. Deletions (1970) are kept.", ["cookie"],
            @"expires=(?!Thu, 01 Jan 1970)[^;]+", "expires=<DATE>"), Matches),
        new(new ScrubRule("JSON Web Token: its nbf/exp/iat claims follow the clock.", ["body"],
            @"eyJ[\w-]+\.[\w-]+\.[\w-]+", "<JWT>")),
        new(new ScrubRule("ASP.NET Core Identity security stamp: random per user.", ["body"],
            @"(SecurityStamp"",""value"":"")[A-Z2-7]{32}", "${1}<STAMP>")),
        new(new ScrubRule("GUID generated at run time.", ["body", "cookie"],
            @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", "<GUID>")),
        new(new ScrubRule("Date and time rendered from the clock (ISO 8601).", ["body"],
            @"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?", "<DATETIME>"), ShowsTheClock),
        new(new ScrubRule("Date and time rendered from the clock (en-US).", ["body"],
            @"\d{1,2}/\d{1,2}/\d{4} \d{1,2}:\d{2}:\d{2}( [AP]M)?( (&#x2B;|[+-])\d{2}:\d{2})?", "<DATETIME>"), ShowsTheClock),
    ];
}
