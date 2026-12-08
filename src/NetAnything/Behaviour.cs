using System.Globalization;
using System.Text.RegularExpressions;

namespace NetAnything;

/// <summary>Turns responses into comparable views, compares them, and explains run-to-run noise.</summary>
public static partial class Behaviour
{
    private const string ErrorPrefix = "ERROR ";

    /// <param name="current">True for the run being judged against a recording; see <see cref="CrossStack.IsServerMade"/>.</param>
    public static StepView View(Response response, IReadOnlyList<ScrubRule> rules, CompareOptions? compare = null, bool current = false)
    {
        if (response.Error is not null)
        {
            return new StepView(response.StepId, [ErrorPrefix + response.Error]);
        }

        if (response.IsRun)
        {
            return RunView(response, rules);
        }

        if (response.Call)
        {
            // The call host already wrote the call's lines (result, exception type, out values, what it printed).
            List<string> call = [.. (response.Body ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => Scrub(line, "body", response, rules))];
            call.AddRange((response.Files ?? []).Select(change => "file: " + Scrub(change, "body", response, rules)));
            call.AddRange((response.Database ?? []).Select(change => "database: " + Scrub(change, "database", response, rules)).Order(StringComparer.Ordinal));
            call.AddRange((response.Outgoing ?? []).Select(outgoing => "outgoing: " + Scrub(outgoing, "outgoing", response, rules)));
            return new StepView(response.StepId, [.. call]);
        }

        // The starting data is not a response; it has no status of its own.
        List<string> lines = response.HasNoAnswer ? [] : [$"status: {response.Status}"];
        // An error page the server made is compared by status alone when the config says so; an empty body counts
        // as one, because the new stack answers with nothing where the old one sent its own page.
        var serverMade = compare?.StatusOnlyServerPages == true && response.Status >= 400 && response.BodySha256 is null && CrossStack.IsServerMade(response.Body, current);
        var incomparable = rules.FirstOrDefault(rule => rule.Incomparable && AppliesTo(rule, response));
        // The content type describes a body; it is left out only where the body itself is not compared because
        // another stack would send none. An incomparable step that succeeds keeps it: a PDF that became an HTML page
        // is a change even when the bytes cannot be compared.
        var bodyNotCompared = serverMade || (incomparable is not null && response.Status >= 400) || response.Status is >= 300 and < 400;
        var ignoredHeaders = (compare?.IgnoreHeaders ?? []).Select(header => header.ToLowerInvariant()).Append(bodyNotCompared ? "content-type" : "").ToHashSet();
        lines.AddRange(response.Headers.Where(h => !ignoredHeaders.Contains(h.Key)).OrderBy(h => h.Key, StringComparer.Ordinal).Select(h => $"{h.Key}: {Scrub(h.Value, "header", response, rules)}"));
        lines.AddRange(response.SetCookies.Select(c => "set-cookie: " + CrossStack.Cookie(Scrub(c, "cookie", response, rules))).Order(StringComparer.Ordinal));

        lines.AddRange((response.Database ?? []).Select(change => "database: " + Scrub(change, "database", response, rules)).Order(StringComparer.Ordinal));
        // Calls stay in the order they were made: capture before confirm is not the same as confirm before capture.
        lines.AddRange((response.Outgoing ?? []).Select(call => "outgoing: " + Scrub(call, "outgoing", response, rules)));
        // A worker's files and the log lines the config asks for.
        lines.AddRange((response.Files ?? []).Select(change => "file: " + Scrub(change, "body", response, rules)));
        lines.AddRange((response.Log ?? []).Select(line => "log: " + Scrub(line, "body", response, rules)));

        // Errors are compared by type; the message and the stack trace are not behaviour.
        var exceptionType = response.Status >= 500 ? ExceptionType().Match(response.Body ?? "") : Match.Empty;
        if (incomparable is not null)
        {
            // A human's reasoned decision for this step comes first: it also covers an error whose type is named
            // differently on another stack.
            lines.Add($"body: <INCOMPARABLE: {incomparable.Why}>");
        }
        else if (exceptionType.Success)
        {
            lines.Add($"exception-type: {exceptionType.Groups[1].Value}");
        }
        else if (response.Status is >= 300 and < 400)
        {
            // What a redirect says is its target; no client reads the page that comes with it.
        }
        else if (serverMade)
        {
            lines.Add("body: <A PAGE THE SERVER MADE, OR NONE>");
        }
        else if (response.BodySha256 is not null)
        {
            lines.Add($"body-sha256: {response.BodySha256}");
        }
        else if (!response.HasNoAnswer)
        {
            var body = Scrub(response.Body ?? "", "body", response, rules);
            var isHtml = response.Headers.GetValueOrDefault("content-type", "").Contains("html", StringComparison.OrdinalIgnoreCase);
            lines.AddRange(compare?.HtmlByStructure == true && isHtml ? CrossStack.HtmlStructure(body) : body.ReplaceLineEndings("\n").Split('\n'));
        }

        return new StepView(response.StepId, [.. lines]);
    }

    // One run of a console program: its exit code, what it printed, the files it changed, and what it stored and sent.
    private static StepView RunView(Response response, IReadOnlyList<ScrubRule> rules)
    {
        static IEnumerable<string> Lines(string text) =>
            text.Length == 0 ? [] : text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');

        // A crash is what .NET prints for an unhandled exception, with the runtime's own exit code for it: compared by
        // the exception type, not its message, stack trace or that exit code, which differs between systems. What the
        // program printed before it is compared as usual. An error the program reports itself is not a crash.
        var crash = response.Status is WindowsCrashExitCode or UnixCrashExitCode ? RunCrash().Match(response.Stderr!) : Match.Empty;
        var stderr = crash.Success ? response.Stderr![..crash.Index] : response.Stderr!;
        List<string> lines = [crash.Success ? "exit-code: <UNHANDLED-EXCEPTION>" : $"exit-code: {response.Status}"];
        var incomparable = rules.FirstOrDefault(rule => rule.Incomparable && AppliesTo(rule, response));
        if (incomparable is not null)
        {
            lines.Add($"output: <INCOMPARABLE: {incomparable.Why}>");
        }
        else
        {
            lines.AddRange(Lines(Scrub(response.Body ?? "", "body", response, rules)).Select(line => "stdout: " + line));
            lines.AddRange(Lines(Scrub(stderr, "body", response, rules)).Select(line => "stderr: " + line));
            if (crash.Success)
            {
                lines.Add($"exception-type: {crash.Groups[1].Value}");
            }
        }

        lines.AddRange((response.Files ?? []).Select(change => "file: " + Scrub(change, "body", response, rules)));
        lines.AddRange((response.Database ?? []).Select(change => "database: " + Scrub(change, "database", response, rules)).Order(StringComparer.Ordinal));
        lines.AddRange((response.Outgoing ?? []).Select(call => "outgoing: " + Scrub(call, "outgoing", response, rules)));
        return new StepView(response.StepId, [.. lines]);
    }

    /// <summary>True when the scrub rules leave nothing of a body to compare, which makes the step incomparable in practice.</summary>
    public static bool IsEntirelyScrubbed(Response response, IReadOnlyList<ScrubRule> rules) =>
        !string.IsNullOrWhiteSpace(response.Body)
        && string.IsNullOrWhiteSpace(Placeholder().Replace(Scrub(response.Body, "body", response, rules), ""));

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
    /// A rule is proposed only for the steps where it removes a difference, or where it guards against
    /// noise that two runs made seconds apart cannot show (see <see cref="CatalogueRule.AlsoWhen"/>).
    /// </summary>
    public static RuleProposal ProposeRules(IReadOnlyList<Response> first, IReadOnlyList<Response> second, IReadOnlyList<ScrubRule> existing, CompareOptions? compare = null)
    {
        var rules = existing.ToList();
        var proposed = new List<ScrubRule>();
        // Each place a rule could apply is decided by itself: noise in a response body must not switch the rule on
        // for the same step's cookies, headers or outgoing calls.
        foreach (var candidate in Catalogue.Concat(MillisecondKeyRules(first.Concat(second))).SelectMany(candidate => candidate.Rule.In.Select(place => candidate with { Rule = candidate.Rule with { In = [place] } })))
        {
            ScrubRule[] withCandidate = [.. rules, candidate.Rule];
            var steps = first.Zip(second)
                .Where(pair =>
                    Differences(pair.First, pair.Second, withCandidate, compare) < Differences(pair.First, pair.Second, rules, compare)
                    || (candidate.AlsoWhen is not null && (candidate.AlsoWhen(candidate.Rule, pair.First) || candidate.AlsoWhen(candidate.Rule, pair.Second))))
                .Select(pair => pair.First.StepId)
                .ToArray();
            // A rule an earlier recording left in scrub.json already hides the difference it was proposed for, so
            // that rule counts as having seen it: a step added since is covered too.
            var seenBefore = rules.Any(other => !other.Incomparable && other.Pattern == candidate.Rule.Pattern && other.Replace == candidate.Rule.Replace && candidate.Rule.In.All(other.In.Contains));
            if (candidate.InEveryStepOnceSeen && (steps.Length > 0 || seenBefore))
            {
                // Two runs that differ in one step show what the form is: a measurement. In another step both runs
                // can print the same small number by chance ("(3 ms)" twice), and a later run then prints another.
                steps = [.. first.Zip(second)
                    .Where(pair => steps.Contains(pair.First.StepId) || Matches(candidate.Rule, pair.First) || Matches(candidate.Rule, pair.Second))
                    .Select(pair => pair.First.StepId)];
            }

            if (NotYetCovered(candidate.Rule with { Steps = steps }, rules) is { } rule)
            {
                rules.Add(rule);
                proposed.Add(rule);
            }
        }

        var clockColumns = ClockColumnRules(first, second).Select(rule => NotYetCovered(rule, existing)).OfType<ScrubRule>().ToList();
        rules.AddRange(clockColumns);
        proposed.AddRange(clockColumns);

        var unexplained = Diff(Views(first, rules, compare), Views(second, rules, compare)).Select(diff => diff.StepId).ToList();
        return new RuleProposal(proposed, unexplained);
    }

    // A number under a JSON key that ends in "Milliseconds" ("durationMilliseconds":28) is a measurement or a setting
    // (a timeout). One candidate per key, proposed only when two runs differ in some step, keeps the setting compared.
    private static IEnumerable<CatalogueRule> MillisecondKeyRules(IEnumerable<Response> responses) => responses
        .SelectMany(response => new[] { response.Body, response.Stderr }.OfType<string>().Concat(response.Files ?? []).Concat(response.Log ?? []))
        .SelectMany(text => MillisecondsKey().Matches(text))
        .Select(match => match.Groups[1].Value)
        // In the order they appear: each rule is judged with the noise to its left already explained.
        .Distinct(StringComparer.Ordinal)
        .Select(key => new CatalogueRule(new ScrubRule($"Number under the JSON key '{key}': differed between two runs.", ["body"],
            $@"(""{Regex.Escape(key)}""\s*:\s*)-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?", "${1}<ELAPSED>"), InEveryStepOnceSeen: true));

    [GeneratedRegex(@"""(\w*milliseconds)""\s*:\s*-?\d", RegexOptions.IgnoreCase)]
    private static partial Regex MillisecondsKey();

    // The rule for the steps where no rule already there does the same; null when none is left. Without this, a rule
    // proposed for what both runs show (the clock, the machine name) would be added again by every record.
    private static ScrubRule? NotYetCovered(ScrubRule rule, IReadOnlyList<ScrubRule> rules)
    {
        var same = rules.Where(other => !other.Incomparable && other.Pattern == rule.Pattern && other.Replace == rule.Replace && rule.In.All(other.In.Contains)).ToList();
        string[] steps = [.. (rule.Steps ?? []).Where(step => !same.Any(other => other.Steps is null || other.Steps.Contains(step)))];
        return steps.Length > 0 ? rule with { Steps = steps } : null;
    }

    /// <param name="current">True for the run being judged against a recording; see <see cref="CrossStack.IsServerMade"/>.</param>
    public static IReadOnlyList<StepView> Views(IReadOnlyList<Response> responses, IReadOnlyList<ScrubRule> rules, CompareOptions? compare = null, bool current = false) =>
        [.. responses.Select(response => View(response, rules, compare, current))];

/// <summary>
    /// Rules for database columns that hold the clock. Each rule names one table and column, so that other
    /// dates stored by the same request (a ship date, a birthday) stay compared.
    /// </summary>
    private static IEnumerable<ScrubRule> ClockColumnRules(IReadOnlyList<Response> first, IReadOnlyList<Response> second)
    {
        var steps = new SortedDictionary<(string Table, string Column), List<string>>();
        foreach (var (a, b) in first.Zip(second))
        {
            var linesA = a.Database ?? [];
            var linesB = b.Database ?? [];
            foreach (var (lineA, lineB) in linesA.Count == linesB.Count ? linesA.Zip(linesB) : [])
            {
                var cellsB = Cells(lineB).ToDictionary(cell => (cell.Table, cell.Column), cell => cell.Value);
                foreach (var (table, column, value) in Cells(lineA))
                {
                    var other = cellsB.GetValueOrDefault((table, column));
                    var differsOnlyByClock = other is not null && other != value && StoredDate().Replace(other, "") == StoredDate().Replace(value, "");
                    var nearNow = StoredDate().Matches(value).Any(match =>
                        DateTimeOffset.TryParse(match.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date)
                        && (DateTimeOffset.Now - date).Duration() < TimeSpan.FromDays(1));
                    if (StoredDate().IsMatch(value) && (differsOnlyByClock || nearNow))
                    {
                        steps.TryAdd((table, column), []);
                        steps[(table, column)].Add(a.StepId);
                    }
                }
            }
        }

        return steps.Select(entry => new ScrubRule(
            $"Clock value stored in {entry.Key.Table}.{entry.Key.Column}.",
            ["database"],
            $@"(?<=^{Regex.Escape(entry.Key.Table)} [+~-] .*\b{Regex.Escape(entry.Key.Column)}(?:=|: (?:\S+ -> )?)){StoredDate()}",
            "<DATETIME>",
            [.. entry.Value.Distinct()]));
    }

    // "table + A=1, B=2", "table - A=1, B=2" or "table ~ key | A: 1 -> 2, B: x -> y".
    private static IEnumerable<(string Table, string Column, string Value)> Cells(string line)
    {
        var parts = DatabaseLine().Match(line);
        if (!parts.Success)
        {
            yield break;
        }

        var cells = parts.Groups["kind"].Value == "~" ? parts.Groups["rest"].Value.Split(" | ", 2)[^1] : parts.Groups["rest"].Value;
        foreach (var cell in cells.Split(", "))
        {
            var named = DatabaseCell().Match(cell);
            if (named.Success)
            {
                yield return (parts.Groups["table"].Value, named.Groups["column"].Value, named.Groups["value"].Value);
            }
        }
    }

    [GeneratedRegex(@"^(?<table>\S+) (?<kind>[+~-]) (?<rest>.*)$")]
    private static partial Regex DatabaseLine();

    [GeneratedRegex(@"^(?<column>\w+)(?:=|: )(?<value>.*)$")]
    private static partial Regex DatabaseCell();

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(\.\d+)?")]
    private static partial Regex StoredDate();

    private static string Scrub(string text, string where, Response response, IReadOnlyList<ScrubRule> rules) => rules
        .Where(rule => !rule.Incomparable && rule.In.Contains(where) && AppliesTo(rule, response))
        .Aggregate(text, (current, rule) => Regex.Replace(current, Pattern(rule), rule.Replace));

    /// <summary>
    /// Stands for the name of the machine the tool runs on, so that a committed rule names no machine and scrubs
    /// whichever one records or gates. A name of one or two characters is too likely to be ordinary text and matches nothing.
    /// </summary>
    public const string MachineNameToken = "{machineName}";

    /// <summary>The machine name the token stands for. Tests set another one to act as a second machine.</summary>
    internal static readonly AsyncLocal<string?> MachineNameOverride = new();

    public static string MachineName => MachineNameOverride.Value ?? Environment.MachineName;

    /// <summary>Stands for the system's temporary folder on the machine the tool runs on.</summary>
    public const string TempPathToken = "{tempPath}";

    /// <summary>
    /// Stands for the folder of the repository the tool works in, written with either kind of slash, or with any number of
    /// backslashes as in JSON, so that a committed rule names no folder and scrubs whichever checkout records or gates.
    /// </summary>
    public const string RepoPathToken = "{repoPath}";

    /// <summary>The repository the token stands for, set by the command that compares. Without one the token matches nothing.</summary>
    internal static readonly AsyncLocal<string?> RepoPath = new();

    private static string RepoPathPattern()
    {
        string[] parts = RepoPath.Value is { } repo ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo)).Split('\\', '/') : [];
        if (parts.All(part => part.Length == 0))
        {
            return "(?!)";
        }

        // Not the start of a longer name: "shop-old" next to "shop" is another folder. A drive root ends in its separator.
        // Any number of backslashes between the parts: two in JSON, four in JSON that is a string inside JSON.
        var path = string.Join(@"(?:\\+|/)", parts.Select(Regex.Escape)) + (parts[^1].Length > 0 ? @"(?![\w-]|\.\w)" : "");
        // Windows does not tell letter case apart in a path, and programs print it in either.
        return OperatingSystem.IsWindows() ? $"(?i:{path})" : path;
    }

    /// <summary>Stands for the UTC offset of the time zone of the machine the tool runs on, as "+03:00" or "+0300".</summary>
    public const string LocalOffsetToken = "{localOffset}";

    /// <summary>The time zone offset the token stands for. Tests set another one to act as a machine elsewhere.</summary>
    internal static readonly AsyncLocal<TimeSpan?> LocalOffsetOverride = new();

    private static string LocalOffset()
    {
        var offset = LocalOffsetValue;
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        return $@"(?:\{sign}{offset:hh\:mm}|\{sign}{offset:hhmm})";
    }

    private static string Pattern(ScrubRule rule)
    {
        var pattern = rule.Pattern
            .Replace(MachineNameToken, MachineName.Length >= 3 ? Regex.Escape(MachineName) : "(?!)", StringComparison.Ordinal)
            .Replace(LocalOffsetToken, LocalOffset(), StringComparison.Ordinal)
            .Replace(TempPathToken, Regex.Escape(Path.GetTempPath()), StringComparison.Ordinal);
        return pattern.Contains(RepoPathToken, StringComparison.Ordinal) ? pattern.Replace(RepoPathToken, RepoPathPattern(), StringComparison.Ordinal) : pattern;
    }

    /// <summary>The offset the token stands for on this machine.</summary>
    public static TimeSpan LocalOffsetValue => LocalOffsetOverride.Value ?? TimeZoneInfo.Local.GetUtcOffset(DateTime.Now);

    // A local time written with the machine's own UTC offset after it, as the clock rules see it before scrubbing.
    // Never on a machine in UTC: there "+00:00" is just as likely an app writing UTC on purpose, and scrubbing it
    // would let a change from UTC to local time pass on a machine elsewhere.
    private static bool ShowsLocalOffset(ScrubRule rule, Response response) =>
        LocalOffsetValue != TimeSpan.Zero
        && Texts(rule, response).Any(text => Regex.IsMatch(text, @"\d{2}:\d{2}(?:[.,]\d+)?(?: [AP]M)? ?" + LocalOffset()));

    // A rule without steps applies everywhere, except an incomparable rule: that one must name its steps.
    private static bool AppliesTo(ScrubRule rule, Response response) =>
        rule.Steps is null ? !rule.Incomparable : rule.Steps.Contains(response.StepId);

    private static bool Matches(ScrubRule rule, Response response) =>
        (rule.In.Contains("cookie") && response.SetCookies.Any(cookie => Regex.IsMatch(cookie, Pattern(rule))))
        || (rule.In.Contains("header") && response.Headers.Values.Any(value => Regex.IsMatch(value, Pattern(rule))))
        || Texts(rule, response).Any(text => Regex.IsMatch(text, Pattern(rule)));

    // For a console run, "body" is all it printed and the files it changed.
    private static IEnumerable<string> Texts(ScrubRule rule, Response response) =>
        (rule.In.Contains("body") ? new[] { response.Body, response.Stderr }.OfType<string>().Concat(response.Files ?? []).Concat(response.Log ?? []) : [])
        .Concat(rule.In.Contains("database") ? response.Database ?? [] : [])
        .Concat(rule.In.Contains("outgoing") ? response.Outgoing ?? [] : []);

    private static int Differences(Response first, Response second, IReadOnlyList<ScrubRule> rules, CompareOptions? compare) =>
        DifferingCharacters(View(first, rules, compare).Lines, View(second, rules, compare).Lines);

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
        if (changed.Length > 0 || expected.Length != actual.Length || expected.Concat(actual).Any(line => line.StartsWith(ErrorPrefix, StringComparison.Ordinal)))
        {
            return changed.Length > 0 ? changed : [.. expected.Select(line => " " + line)];
        }

        // Same lines, another order (or another count of a repeated line): show both in full.
        return ["the same lines in another order:", .. expected.Select(line => "-" + line), .. actual.Select(line => "+" + line)];
    }

    // ASP.NET Core developer exception page ("<div class="titleerror">Type: message</div>"), the classic ASP.NET
    // error page ("<b> Exception Details: </b>Namespace.Type: message") or a plain-text dump ("Namespace.Type: message").
    // ... or what .NET prints when a console program crashes ("Unhandled exception. Namespace.Type: message").
    [GeneratedRegex(@"(?:class=""titleerror"">\s*|Exception Details: </b>\s*|^)(?:[\w.]+\.)?(\w+(?:Exception|Error)):", RegexOptions.Multiline)]
    private static partial Regex ExceptionType();

    // What .NET prints when a console program crashes: "Unhandled exception. Namespace.Type: message".
    [GeneratedRegex(@"^Unhandled exception\.\s*(?:[\w.]+\.)?(\w+)(?::|\r?$)", RegexOptions.Multiline)]
    private static partial Regex RunCrash();

    // The exit code of a process that ended on an unhandled exception: 0xE0434352 on Windows, SIGABRT elsewhere.
    private const int WindowsCrashExitCode = unchecked((int)0xE0434352);
    private const int UnixCrashExitCode = 134;

    [GeneratedRegex(@"<[A-Z0-9-]+>")]
    private static partial Regex Placeholder();

    // Two runs seconds apart can render the same clock value; a value within a day of now is still the clock.
    private static bool ShowsTheClock(ScrubRule rule, Response response) =>
        Texts(rule, response).SelectMany(text => Regex.Matches(text, Pattern(rule))).Any(match =>
            DateTimeOffset.TryParse(match.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var value)
            && (DateTimeOffset.Now - value).Duration() < TimeSpan.FromDays(1));

    /// <summary>
    /// Values left in a recording that look like a date or a time and are close to the clock: today's date (also
    /// without separators, as in a file name) or a time within a day of now. Two runs made seconds apart agree on
    /// them, so no rule was proposed; if they follow the clock, a gate on another day fails. Only for a warning.
    /// </summary>
    public static IReadOnlyList<(string Value, string[] Steps)> ClockLookalikes(IReadOnlyList<StepView> views) =>
    [
        .. views
            .SelectMany(view => view.Lines.SelectMany(line => DateOrTime().Matches(line)).Select(match => (match.Value, view.Id)))
            .Where(found => IsNearNow(found.Value))
            .GroupBy(found => found.Value, found => found.Id)
            .Select(group => (group.Key, group.Distinct().ToArray())),
    ];

    private static readonly string[] DateForms = ["yyyyMMdd", "yyyy-MM-dd", "M/d/yyyy", "d.M.yyyy"];
    private static readonly string[] DateAndTimeForms =
        [.. DateForms.SelectMany(day => new[] { "H:mm", "H:mm:ss", "h:mm tt", "h:mm:ss tt" }.Select(time => $"{day} {time}"))];

    private static bool IsNearNow(string value)
    {
        var text = value.Replace('T', ' ');
        if (DateTime.TryParseExact(text, DateForms, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            // The day alone: today, or the day before or after it for a program that writes UTC.
            return (DateTime.Today - day).Duration() <= TimeSpan.FromDays(1);
        }

        return DateTime.TryParseExact(text, DateAndTimeForms, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            && (DateTime.Now - time).Duration() < TimeSpan.FromDays(1);
    }

    // A date as yyyy-MM-dd, M/d/yyyy or d.M.yyyy, with or without a time after it, or eight digits that may be yyyyMMdd.
    [GeneratedRegex(@"(?<!\d)(?:(?:\d{4}-\d{2}-\d{2}|\d{1,2}[/.]\d{1,2}[/.]\d{4})(?:[T ]\d{1,2}:\d{2}(?::\d{2})?(?: [AP]M)?)?|\d{8})(?!\d)")]
    private static partial Regex DateOrTime();

    /// <param name="AlsoWhen">Proposes the rule even though the two runs agree, for noise they cannot show.</param>
    /// <param name="InEveryStepOnceSeen">A rule proposed because two runs differ in some step is proposed for every step that shows the form.</param>
    private sealed record CatalogueRule(ScrubRule Rule, Func<ScrubRule, Response, bool>? AlsoWhen = null, bool InEveryStepOnceSeen = false);

    // Clock rules replace the digits only: the time zone suffix and the 12/24-hour form stay comparable.
    private static readonly CatalogueRule[] Catalogue =
    [
        new(new ScrubRule("Anti-forgery token in a form: random per response.", ["body"],
            @"(name=""__RequestVerificationToken""[^>]*value="")[^""]+", "${1}<TOKEN>")),
        new(new ScrubRule("Anti-forgery cookie name ends in a hash of the app's folder path.", ["cookie"],
            @"^\.AspNetCore\.Antiforgery\.[\w-]+", ".AspNetCore.Antiforgery.<APP-PATH-HASH>"), Matches),
        new(new ScrubRule("Web Forms view state and event validation: opaque, signed with a key that differs per machine.", ["body"],
            @"(name=""__(?:VIEWSTATE|EVENTVALIDATION)""[^>]*value="")[^""]*", "${1}<STATE>"), Matches),
        new(new ScrubRule("Classic ASP.NET session, anti-forgery and sign-in cookies: random or encrypted per response.", ["cookie"],
            @"^(ASP\.NET_SessionId|__RequestVerificationToken[^=]*|\.ASPXAUTH|\.AspNet\.ApplicationCookie)=[^;]+", "${1}=<PROTECTED>")),
        new(new ScrubRule("Data-protected cookie value: random per response, key ring per machine.", ["cookie"],
            @"^([^=]+)=CfDJ8[\w-]+", "${1}=<PROTECTED>")),
        new(new ScrubRule("Cookie expiry is relative to the current date. Deletions (1970) are kept.", ["cookie"],
            @"expires=(?!Thu, 01 Jan 1970)[^;]+", "expires=<DATE>"), Matches),
        new(new ScrubRule("JSON Web Token: its nbf/exp/iat claims follow the clock.", ["body", "outgoing"],
            @"eyJ[\w-]+\.[\w-]+\.[\w-]+", "<JWT>")),
        new(new ScrubRule("ASP.NET Core Identity security stamp: random per user.", ["body"],
            @"(SecurityStamp"",""value"":"")[A-Z2-7]{32}", "${1}<STAMP>")),
        new(new ScrubRule("ASP.NET Core Identity password hash: salted, so different on every seeding.", ["database"],
            @"AQAAAA[A-Za-z0-9+/=]{20,}", "<PASSWORD-HASH>"), Matches),
        new(new ScrubRule("ASP.NET Core Identity security stamp stored for a user: random per user.", ["database"],
            @"(SecurityStamp=)[A-Z2-7]{32}", "${1}<STAMP>"), Matches),
        new(new ScrubRule("Name of the machine the app runs on: another machine, or a build server, has another.", ["body", "header", "database", "outgoing"],
            @"(?i)\b" + MachineNameToken + @"\b", "<MACHINE>"), Matches),
        new(new ScrubRule("Path in the system's temporary folder: a scratch name per run, another folder on another machine.", ["body"],
            TempPathToken + @"[^\s""'<>|]*", "<TEMP-PATH>"), Matches),
        // Durations: in milliseconds always a measurement; in seconds or as a TimeSpan possibly data ("expires in
        // 30 s", a configured timeout), so those are scrubbed only where two runs showed them changing.
        new(new ScrubRule("Duration a program measured (Stopwatch.Elapsed): differs from run to run.", ["body"],
            @"\b\d{2}:\d{2}:\d{2}\.\d{7}\b", "<ELAPSED>")),
        new(new ScrubRule("Duration in milliseconds a program reported (\"took 12 ms\"): differs on every run and every machine.", ["body"],
            @"(?i)\b(took|in|after|elapsed:?|duration:?)\s+\d+(?:[.,]\d+)?\s?(ms|milliseconds?)\b", "${1} <ELAPSED>"), Matches),
        new(new ScrubRule("Duration in seconds a program reported (\"took 3 s\"): differed between two runs.", ["body"],
            @"(?i)\b(took|in|after|elapsed:?|duration:?)\s+\d+(?:[.,]\d+)?\s?(s|secs?|seconds?)\b", "${1} <ELAPSED>")),
        new(new ScrubRule("GUID generated at run time.", ["body", "cookie", "header", "outgoing"],
            @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", "<GUID>")),
        new(new ScrubRule("Date and time rendered from the clock (ISO 8601).", ["body", "outgoing"],
            @"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?", "<DATETIME>"), ShowsTheClock),
        new(new ScrubRule("Date and time rendered from the clock (en-US, 12-hour).", ["body"],
            @"\d{1,2}/\d{1,2}/\d{4} \d{1,2}:\d{2}:\d{2} [AP]M", "<DATETIME-12H>"), ShowsTheClock),
        new(new ScrubRule("Date and time rendered from the clock (en-US, 24-hour).", ["body"],
            @"\d{1,2}/\d{1,2}/\d{4} \d{1,2}:\d{2}:\d{2}(?! [AP]M)", "<DATETIME-24H>"), ShowsTheClock),
        // Only where two runs differ: a program prints a file's time in the same form, and that is not hidden without
        // being asked (record warns about a value near the clock that both runs agree on).
        new(new ScrubRule("Date and time written with a space, as a log line starts (\"2026-12-07 12:55:11.170\"): differed between two runs.", ["body", "outgoing"],
            @"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}([.,]\d+)?", "<DATETIME-SPACE>")),
        // After the clock rules, so that it only touches an offset next to a time they replaced. An offset that is
        // not the machine's own stays compared, and so does one after a time that is data.
        new(new ScrubRule("UTC offset of the machine's time zone after a local time: another machine can be in another time zone.", ["body", "outgoing"],
            @"(<DATETIME(?:-12H|-24H|-SPACE)?>)( ?)" + LocalOffsetToken, "${1}${2}<LOCAL-OFFSET>"), ShowsLocalOffset),
        // Without a word that says it was measured it may be a setting ("polling every (5000 ms)"), so only when two runs differ in some step.
        // Last: whether a rule removes a difference is seen from the ends of a line, and by now the other noise is gone.
        new(new ScrubRule("Duration in milliseconds in parentheses (\"(57 ms)\"): differed between two runs.", ["body"],
            @"(?i)\(\d+(?:[.,]\d+)?\s?(?:ms|milliseconds?)\)", "(<ELAPSED>)"), InEveryStepOnceSeen: true),
    ];
}
