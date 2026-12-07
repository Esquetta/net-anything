namespace NetAnything;

public static partial class Commands
{
    /// <summary>Runs the unchanged app twice, explains the noise between the runs, and writes a locked recording.</summary>
    /// <param name="keepAnswers">Serve the stand-ins from the answers of the earlier recording instead of asking the real services again.</param>
    public static async Task<int> RecordAsync(Workspace workspace, TextWriter output, IReadOnlyDictionary<string, string>? appEnvironment, bool keepAnswers = false)
    {
        Behaviour.RepoPath.Value = workspace.RepoDirectory;
        var baseCommit = RecordingLock.BaseCommitForRecording(workspace);
        if (Refused(output, SourceChecks.HiddenSources(workspace.RepoDirectory)))
        {
            return 1;
        }

        // The real services are asked once. The baseline is then measured against their stored answers,
        // so that a service whose answers vary cannot make the baseline look unstable.
        var usesStandIns = workspace.Config.StandIns is { Length: > 0 };
        IReadOnlyList<Exchange> answers = keepAnswers ? KeptAnswers(workspace, usesStandIns)
            : usesStandIns ? (await AppRun.ReplayAsync(workspace, appEnvironment, storedAnswers: null)).Captured
            : [];
        var first = (await AppRun.ReplayAsync(workspace, appEnvironment, answers)).Responses;
        var second = (await AppRun.ReplayAsync(workspace, appEnvironment, answers)).Responses;

        var failed = first.Concat(second).Where(response => response.Error is not null).ToList();
        if (failed.Count > 0)
        {
            output.WriteLine("FAIL: these steps could not run, so there is no baseline:");
            foreach (var response in failed.DistinctBy(response => response.StepId))
            {
                output.WriteLine($"  {response.StepId}: {response.Error}");
            }

            return 1;
        }

        // A call the stand-in could not answer means the app ran on an error path; that is no baseline.
        var unanswered = first.Concat(second).SelectMany(response => (response.Outgoing ?? []).Where(call => call.EndsWith(StandIns.NoAnswer, StringComparison.Ordinal)).Select(call => $"  {response.StepId}: {call}")).Distinct().ToList();
        if (unanswered.Count > 0)
        {
            output.WriteLine(keepAnswers
                ? $"FAIL: these calls have no answer in {Workspace.FolderName}/outgoing.json, so there is no baseline. The real services were not asked:"
                : "FAIL: these calls got no recorded answer when the app was run again, so there is no baseline:");
            unanswered.ForEach(output.WriteLine);
            output.WriteLine(keepAnswers
                ? "The app's calls are not the ones the answers were stored for. Run 'net-anything record' without --keep-answers to ask the real services again."
                : "The address or body of such a call changes on every run. Make it stable for the recording.");
            return 1;
        }

        var existing = workspace.ScrubRules;
        var compare = workspace.Config.Compare;
        compare?.Validate();
        var proposal = Behaviour.ProposeRules(first, second, existing, compare);
        ScrubRule[] rules = [.. existing, .. proposal.Rules];
        if (proposal.UnexplainedSteps.Count > 0)
        {
            output.WriteLine("FAIL: two runs of the unchanged app differ and no rule explains it. Nothing was recorded.");
            WriteDiffs(output, Behaviour.Diff(Behaviour.Views(first, rules, compare), Behaviour.Views(second, rules, compare)));
            output.WriteLine($"Make the app deterministic, or add a rule with a reason to {Workspace.FolderName}/scrub.json.");
            return 1;
        }

        // A worker whose steps changed nothing that is watched would pass any gate: there is nothing to compare.
        var views = Behaviour.Views(first, rules, compare);
        if (workspace.Config.IsWorker && views.Where(view => view.Id is not (Response.StartStep or Response.EndStep)).All(view => view.Lines.Length == 0))
        {
            output.WriteLine("FAIL: no step of the worker changed anything that is watched, so a gate would pass whatever the worker does. Nothing was recorded.");
            output.WriteLine($"Check that the databases, files, standIns or compareLog in {Workspace.FolderName}/config.json are what the worker changes, and that each step's trigger reaches it (waitForLog, or a longer quietMilliseconds for a worker that polls slowly).");
            return 1;
        }

        workspace.Write("scrub.json", rules);
        workspace.Write("recording.json", new Recording([.. views], Recording.CurrentFormat));
        // Kept answers are the file as it is; writing them again could only change its bytes.
        if (usesStandIns && !keepAnswers)
        {
            workspace.Write("outgoing.json", answers);
        }

        workspace.Write("lock.json", new Lock(baseCommit, workspace.HashLockedFiles()));

        // Counted as the gate counts them: the starting data and what the app does while it stops are not steps.
        output.WriteLine($"Recorded {first.Count(response => response.StepId is not (Response.StartStep or Response.EndStep))} steps; two runs of the unchanged app match.");
        foreach (var rule in proposal.Rules)
        {
            output.WriteLine($"  new scrub rule ({string.Join(", ", rule.In)}): {rule.Why}");
            if (rule.Pattern.Contains(Behaviour.MachineNameToken, StringComparison.Ordinal))
            {
                // A machine named like an ordinary word would hide that word too; only a human reading the pages can tell.
                output.WriteLine($"    It replaces '{Behaviour.MachineName}' in {string.Join(", ", rule.Steps ?? [])}. If that is also an ordinary word on those pages, the rule hides it there too: check the recording before committing.");
            }

            if (rule.Pattern.Contains(Behaviour.LocalOffsetToken, StringComparison.Ordinal))
            {
                // An app that writes a fixed time zone which happens to be this machine's looks the same as one that writes local time.
                var offset = Behaviour.LocalOffsetValue;
                output.WriteLine($"    It treats {(offset < TimeSpan.Zero ? "-" : "+")}{offset:hh\\:mm} after a time as this machine's time zone in {string.Join(", ", rule.Steps ?? [])}. If the app writes a fixed time zone there, remove the rule from {Workspace.FolderName}/scrub.json and record again: otherwise a change to local time passes on a machine in another zone.");
            }
        }

        WriteIncomparable(output, rules, compare);
        foreach (var response in first.Where(response => response.Status < 500 && Behaviour.IsEntirelyScrubbed(response, rules)))
        {
            output.WriteLine($"  not compared: body of {response.StepId} (the scrub rules leave nothing of it)");
        }

        // Two runs seconds apart cannot show a value that changes by the day or the hour. Nothing is hidden for it:
        // only a human can tell a file's time or the day in a file name from a date that is data.
        var lookalikes = Behaviour.ClockLookalikes(views);
        foreach (var (value, steps) in lookalikes.Take(ClockWarningsShown))
        {
            output.WriteLine($"  warning: '{value}' in {string.Join(", ", steps)} is the same in both runs and close to the clock. If it follows the clock (a file's time, the day in a file name), the gate fails on another day: add a scrub rule with a reason to {Workspace.FolderName}/scrub.json and record again.");
        }

        if (lookalikes.Count > ClockWarningsShown)
        {
            output.WriteLine($"  warning: {lookalikes.Count - ClockWarningsShown} more values close to the clock are not listed; look for today's date in {Workspace.FolderName}/recording.json.");
        }

        if (first.Any(response => response.Database is not null) && first.Where(response => response.StepId != Response.StartStep).All(response => response.Database!.Count == 0))
        {
            output.WriteLine("  note: no request changed any data. If you expected changes, check that the tool reads the database the app writes to.");
        }

        if (usesStandIns)
        {
            output.WriteLine(keepAnswers
                ? $"  note: the {answers.Count} answers in {Workspace.FolderName}/outgoing.json were kept from the earlier recording; the real services were not asked. recording.json holds the addresses and bodies of the app's calls: read it before you commit it."
                : $"  note: {Workspace.FolderName}/outgoing.json holds {answers.Count} answers of the real services as they were received, and recording.json holds the addresses and bodies of the app's calls. Read both before you commit them, and record against test accounts.");
            foreach (var outage in answers.Where(answer => answer.Status >= 500))
            {
                output.WriteLine($"  note: {outage.StandIn} answered {outage.Method} {outage.Path} with {outage.Status}; that error is now what every gate replays.");
            }

            foreach (var unused in workspace.Config.StandIns!.Where(standIn => answers.All(answer => answer.StandIn != standIn.Name)))
            {
                output.WriteLine($"  note: the app never called the stand-in '{unused.Name}'. Check that the app's address for it uses {{standIn:{unused.Name}}}.");
            }
        }

        output.WriteLine($"Commit {Workspace.FolderName}/ by itself, on the base branch, before changing the app.");
        return 0;
    }

    /// <summary>
    /// The answers of the earlier recording, for a recording that is made again without asking the real services
    /// (an answer that differs every time, such as a model's, would otherwise make every recording another one).
    /// Only as the lock holds them: an edited file would put answers no service gave into the baseline.
    /// </summary>
    private static Exchange[] KeptAnswers(Workspace workspace, bool usesStandIns)
    {
        if (!usesStandIns)
        {
            throw new ToolException($"--keep-answers is for an app with standIns in {Workspace.FolderName}/config.json; this one has none.");
        }

        if (!workspace.Exists("outgoing.json") || !workspace.Exists("lock.json"))
        {
            throw new ToolException($"--keep-answers reuses the answers of an earlier recording, and there is none ({Workspace.FolderName}/outgoing.json and lock.json). Run 'net-anything record' without it first.");
        }

        if (workspace.Lock.Files?.GetValueOrDefault("outgoing.json") is not { } recorded)
        {
            throw new ToolException($"{Workspace.FolderName}/lock.json was written by an older version of the tool and does not say what the answers were. Record without --keep-answers.");
        }

        if (recorded != workspace.HashLockedFiles()["outgoing.json"])
        {
            throw new ToolException($"{Workspace.FolderName}/outgoing.json was changed after it was recorded. --keep-answers reuses the answers as the real services gave them: restore the file, or record without --keep-answers.");
        }

        return workspace.Outgoing;
    }

    /// <summary>Passes only when every recorded step still gets the same answer.</summary>
    public static async Task<int> GateAsync(Workspace workspace, TextWriter output, IReadOnlyDictionary<string, string>? appEnvironment, string? baseBranch, bool allowUnported = false)
    {
        Behaviour.RepoPath.Value = workspace.RepoDirectory;
        // Read first: a recording in an older form cannot be compared, whatever else is true of it.
        var recording = workspace.Recording;
        var compare = workspace.Config.Compare;
        compare?.Validate();
        output.WriteLine(RecordingLock.Verify(workspace, baseBranch));
        // The change is judged before the app is run: a gate must not pass on behaviour that was faked.
        if (Refused(output, [.. SourceChecks.HiddenSources(workspace.RepoDirectory, workspace.Lock.BaseCommit), .. SourceChecks.Violations(workspace, workspace.Lock.BaseCommit)]))
        {
            return 1;
        }

        var rules = workspace.ScrubRules;
        var current = (await AppRun.ReplayAsync(workspace, appEnvironment, workspace.Outgoing, changedApp: true)).Responses;
        var allDiffs = Behaviour.Diff(recording.Steps, Behaviour.Views(current, rules, compare, current: true));

        // The starting data and a worker's stop are not steps, so they are not counted; when they differ, that is said apart.
        var stepIds = recording.Steps.Select(step => step.Id).Where(id => id is not (Response.StartStep or Response.EndStep)).ToList();
        var startDiffers = allDiffs.Any(diff => diff.StepId == Response.StartStep);
        var endDiffers = allDiffs.Any(diff => diff.StepId == Response.EndStep);
        output.WriteLine($"{stepIds.Count - allDiffs.Count(diff => stepIds.Contains(diff.StepId))}/{stepIds.Count} steps match"
            + (startDiffers ? "; the starting data differs" : "") + (endDiffers ? "; what the app does while it stops or closes differs" : "") + ".");
        WriteIncomparable(output, rules, compare);

        var requests = workspace.Requests;
        var unported = Unported(requests, recording, current);
        if (unported.Count > 0)
        {
            output.WriteLine($"{requests.Length - unported.Count} of {requests.Length} steps served by the new app.");
            output.WriteLine($"  not ported yet: {string.Join(", ", unported)}");
        }

        // Only when asked to: a step that is not ported is counted above instead of compared. Without the option
        // it is a difference like any other, and the gate fails.
        var diffs = allowUnported ? allDiffs.Where(diff => !unported.Contains(diff.StepId)).ToList() : allDiffs;
        WriteDiffs(output, diffs);
        if (allowUnported && diffs.Count == 0 && unported.Count > 0)
        {
            // Exit code 0 so that work under way can be checked, but never the word an agent reports as success.
            output.WriteLine($"PASS WITH UNPORTED STEPS: not done. {(unported.Count == 1 ? "1 step is" : $"{unported.Count} steps are")} not ported yet; the work is done when 'net-anything gate' passes without --allow-unported.");
            return 0;
        }

        output.WriteLine(diffs.Count == 0 ? "PASS" : "FAIL");
        return diffs.Count == 0 ? 0 : 1;
    }

    /// <summary>
    /// Steps of a route the changed app does not serve yet: it answers 404 where the recording has another status.
    /// A step that could not be sent because it needs a token or a value from such a step is one of them.
    /// Any other answer, a failure included, is the changed app's own and is compared.
    /// </summary>
    private static List<string> Unported(RequestStep[] requests, Recording recording, IReadOnlyList<Response> current)
    {
        var recordedStatus = recording.Steps
            .Select(step => (step.Id, Status: RecordedStatus().Match(step.Lines.FirstOrDefault() ?? "")))
            .Where(step => step.Status.Success)
            .ToDictionary(step => step.Id, step => step.Status.Groups[1].Value);
        var responses = current.ToDictionary(response => response.StepId);
        var unported = new List<string>();
        var missingValues = new List<string>();
        foreach (var step in requests)
        {
            if (!responses.TryGetValue(step.Id, out var response) || !recordedStatus.TryGetValue(step.Id, out var recorded))
            {
                continue;
            }

            var notFound = response.Status == 404 && recorded != "404";
            // Only these two errors: a step that failed for any other reason (no answer, a dropped connection) is compared.
            var blocked = response is { Status: 0, Error: not null }
                && ((unported.Contains(step.AntiforgeryFrom ?? "") && response.Error == AppRun.NoTokenIn(step.AntiforgeryFrom!))
                    || missingValues.Any(name => response.Error == AppRun.NotCaptured(name)));
            if (notFound || blocked)
            {
                unported.Add(step.Id);
                missingValues.AddRange(step.Capture?.Keys.AsEnumerable() ?? []);
            }
        }

        return unported;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^status: (\d+)$")]
    private static partial System.Text.RegularExpressions.Regex RecordedStatus();

    private static bool Refused(TextWriter output, IReadOnlyList<string> violations)
    {
        if (violations.Count == 0)
        {
            return false;
        }

        output.WriteLine("FAIL: the code is not acceptable:");
        foreach (var violation in violations)
        {
            output.WriteLine("  " + violation);
        }

        return true;
    }

    private const int ClockWarningsShown = 5;
    private const int LineLimit = 400;
    private const int ShownAroundADifference = 100;

    internal static void WriteDiffs(TextWriter output, IReadOnlyList<StepDiff> diffs)
    {
        foreach (var diff in diffs)
        {
            output.WriteLine($"=== {diff.StepId}");
            foreach (var line in diff.Lines)
            {
                output.WriteLine(line.Length > LineLimit ? Cut(line, diff.Lines) : line);
            }
        }
    }

    // A long line is cut. Where that would hide the place it differs from the line it replaced or was replaced by (a
    // '-' line and a '+' line that start the same), the surroundings of the first difference are shown as well.
    private static string Cut(string line, string[] lines)
    {
        var cut = line[..LineLimit] + " ...";
        var otherSide = line[0] switch { '-' => '+', '+' => '-', _ => '\0' };
        // The counterpart is the line of the other side that starts most like this one.
        var shared = lines.Where(other => other.Length > 0 && other[0] == otherSide && !other.AsSpan(1).SequenceEqual(line.AsSpan(1)))
            .Select(other => 1 + other.AsSpan(1).CommonPrefixLength(line.AsSpan(1)))
            .DefaultIfEmpty(0)
            .Max();
        if (shared < LineLimit - 20)
        {
            return cut;
        }

        var from = Math.Max(shared - ShownAroundADifference, LineLimit);
        var to = Math.Min(shared + ShownAroundADifference, line.Length);
        return line[..LineLimit] + (from > LineLimit ? " ... " : "") + line[from..to] + (to < line.Length ? " ..." : "")
            + (shared < line.Length ? $" [first difference at character {shared + 1} of {line.Length}]" : $" [ends here after {line.Length} characters; the other line goes on]");
    }

    private static void WriteIncomparable(TextWriter output, IReadOnlyList<ScrubRule> rules, CompareOptions? compare)
    {
        foreach (var ignored in compare?.Describe() ?? [])
        {
            output.WriteLine($"  not compared: {ignored}");
        }

        foreach (var rule in rules.Where(rule => rule.Incomparable))
        {
            output.WriteLine($"  not compared: body of {string.Join(", ", rule.Steps ?? [])}, and its exception type and content type if it is an error ({rule.Why})");
        }
    }
}
