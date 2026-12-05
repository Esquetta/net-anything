using System.Text;

namespace NetAnything;

/// <summary>
/// Writes what a coding agent needs to work with the gate: the rules, a skill with the workflow, and starter
/// files for a repository that has no recording yet. Running it again only refreshes its own sections.
/// </summary>
public static class Setup
{
    private const string Start = "<!-- net-anything:start -->";
    private const string End = "<!-- net-anything:end -->";

    /// <summary>Marks a skill file as written by this command, so that a hand-written one is never replaced.</summary>
    private const string SkillStamp = "<!-- net-anything:skill";

    private const string AgentRules = Start + """

        ## Behaviour gate (net-anything)

        `.netanything/` holds a recording of how this app behaves: the answers to a fixed list of requests, and, when configured, what each request leaves in the database and which calls it makes to other services. When you change, upgrade or refactor the app:

        1. The work is done when `net-anything gate`, without options that loosen it, exits 0 and prints `PASS`. A green build and passing tests are not enough. `--allow-unported` only shows progress on a port done route by route; its `PASS WITH UNPORTED STEPS` is not done.
        2. Do not edit anything in `.netanything/`, and do not run `net-anything record` after you have changed the app. The gate refuses both.
        3. When the gate fails, read the differing lines and fix the app. Do not change the requests, the scrub rules or the tests to make it pass, and do not remove or skip tests.
        4. If you believe a difference is harmless (for example a framework default that changed), stop and report it: which step, which lines, and why. Accepting a difference is the human's decision. It takes a rule with a reason, committed on the base branch, and a new recording of the original code.
        5. Before you report the work as finished, commit it and run `net-anything probe`. Include its "Caught N of M" line and its MISSED lines in your report. A passing gate only covers what the recorded requests reach, and probe only looks at the last commit.

        If a command fails for a reason that is not about the app, run `net-anything doctor`.

        """ + End;

    private const string ClaudeNote = Start + """

        ## Behaviour gate (net-anything)

        The rules in the "Behaviour gate (net-anything)" section of AGENTS.md apply to you: @AGENTS.md

        Use the `net-anything` skill for the workflow.

        """ + End;

    private const string Skill = """
        ---
        name: net-anything
        description: Use when upgrading, migrating or refactoring this .NET app, or when asked whether a change kept its behaviour. Covers recording the original behaviour, running the behaviour gate, reading its output and reporting.
        ---

        <!-- net-anything:skill - written by 'net-anything setup'. Running setup again replaces this file; remove this line to keep your own version. -->

        # net-anything

        `net-anything` records how the running app answers a fixed list of requests and later refuses a change until the app answers the same way. You drive it; it never calls a model. The rules are in the "Behaviour gate (net-anything)" section of `AGENTS.md`; this file is the workflow.

        ## Before you change anything

        1. Run `net-anything doctor` (add `--base <branch>` if the base branch is not the remote default, `main` or `master`). Fix what it reports before going on.
        2. If doctor says `recording: none yet`, make one on the original code (next section). If there is one, go to "After you changed the app".

        ## Making the first recording

        Do this on the base branch, before any change to the app.

        1. Commit the files `net-anything setup` wrote (`AGENTS.md`, `CLAUDE.md`, `.claude/`) in a commit of their own. `record` refuses to run while anything outside `.netanything/` is uncommitted.
        2. If there is no `.netanything/` folder, run `net-anything init` (with `--project <path>` when it lists several projects): it writes a draft of both files from what the repository shows. Then complete `.netanything/config.json`: a start command that builds and runs the current code (for example `dotnet run --project <web project> --no-launch-profile`), the base URL, and a path that answers once the app is up. Use paths relative to the repository root. Point the app at a test database, never a real one.
        3. Complete `.netanything/requests.json` with requests that exercise the behaviour that matters: pages, forms, error cases, signed-in flows. A form post that needs an anti-forgery token names the step whose page holds the token in `antiforgeryFrom`. For an HTTP app or a library, `net-anything coverage` then lists the routes or public members no step reaches yet (add `--in <folder of the app project>` in a repository with several projects): add steps for the ones that matter, and tell the human which ones you left out.
        4. Run `net-anything record`. It runs the app twice and explains the differences between the runs. If it reports differences no rule explains, make the app deterministic for the recording or tell the human which values vary.
        5. Ask the human to read `.netanything/recording.json` (and `outgoing.json` if present) and to commit `.netanything/` by itself on the base branch. Do not continue before that commit exists.

        ## After you changed the app

        1. Work on a branch. Never touch `.netanything/`.
        2. Run `net-anything gate` (with the same `--base <branch>` as above, if any). Exit code 0 and `PASS` mean every recorded step still behaves the same. While a port is done route by route, `net-anything gate --allow-unported` checks the routes ported so far and lists the steps whose routes still answer "not found"; `PASS WITH UNPORTED STEPS` means go on porting, not that you are finished.
        3. On `FAIL`, read the output:

        | Output | Meaning | What to do |
        | --- | --- | --- |
        | `=== <step>` with `-`/`+` lines | That step now answers, stores or sends something else. `-` is the recording, `+` is now. | Fix the app. |
        | `(no recorded answer)` | The app made a call to another service that the recording does not contain. | Find why the call changed. |
        | `FAIL: the code is not acceptable` | A test was removed or disabled, or a recorded answer appears as a literal in the code. | Undo that. |
        | `... was changed after recording`, `uncommitted changes in .netanything/`, `must be committed by itself` or `not part of <branch>` | `.netanything/` was edited, or recorded again on changed code. | Restore `.netanything/` from the base branch. |
        | `The app could not be started` | The app does not build or does not come up. | Fix the build; run `net-anything doctor`. |
        | `The database ... could not be read` | The app answers but did not create or open its database. | Read the "Last output of the app" lines under the failure: the app's own error is there. If it is not, start the app yourself with the command and environment from `.netanything/config.json`, read its log, and stop it again. |

        4. If a difference looks harmless, stop and report it to the human with the step and the lines. Do not add scrub rules yourself.

        ## Before you say you are done

        Commit your work, then run `net-anything probe` (add `--in <folder of the app project>` in a repository with several projects). probe looks at the last commit only; if it prints that uncommitted changes are not part of it, say so. Report its "Caught N of M" line and list the MISSED lines: they are code no recorded request checks, so the gate says nothing about them.

        ## Never

        - Edit, delete or regenerate files in `.netanything/`.
        - Run `net-anything record` on changed code.
        - Remove, skip or empty tests, or change requests, to get a pass.
        - Report success while the gate fails or was not run.
        """;

    public static int Run(Workspace workspace, TextWriter output)
    {
        RecordingLock.RequireRepoRoot(workspace.RepoDirectory);
        var root = workspace.RepoDirectory;

        // Everything is checked before anything is written: a file with broken markers must not leave the others half done.
        var agents = Merge(root, "AGENTS.md", AgentRules);
        var claudeIsAgents = new FileInfo(Path.Combine(root, "CLAUDE.md")).LinkTarget is not null;
        (string Text, bool Bom)? claude = claudeIsAgents ? null : Merge(root, "CLAUDE.md", ClaudeNote);

        Write(output, root, "AGENTS.md", agents);
        if (claude is not null)
        {
            Write(output, root, "CLAUDE.md", claude.Value);
        }
        else
        {
            output.WriteLine("kept  CLAUDE.md (a link; the rules are in AGENTS.md)");
        }

        const string skillPath = ".claude/skills/net-anything/SKILL.md";
        var existingSkill = Read(Path.Combine(root, skillPath));
        if (existingSkill is not null && !existingSkill.Value.Text.Contains(SkillStamp, StringComparison.Ordinal))
        {
            output.WriteLine($"kept  {skillPath} (not written by setup; delete it to get the current one)");
        }
        else
        {
            Write(output, root, skillPath, (Skill + "\n", existingSkill?.Bom ?? false));
        }

        // Starter files are only for a repository that has none; an existing folder may be locked by a recording.
        if (Directory.Exists(Path.Combine(root, Workspace.FolderName)))
        {
            output.WriteLine($"kept  {Workspace.FolderName}/ (already there)");
        }
        else
        {
            // The same draft 'net-anything init' writes: made from the project the repository shows.
            Init.Draft draft;
            try
            {
                draft = Init.Make(root, project: null);
            }
            catch (ToolException several)
            {
                output.WriteLine($"no {Workspace.FolderName}/ yet. {several.Message}");
                output.WriteLine("Commit what setup wrote in a commit of its own before you record: record needs a clean working tree.");
                return 0;
            }

            Write(output, root, $"{Workspace.FolderName}/config.json", (draft.Config + "\n", false));
            Write(output, root, $"{Workspace.FolderName}/requests.json", (draft.Requests + "\n", false));
            foreach (var note in draft.Notes)
            {
                output.WriteLine(note);
            }

            output.WriteLine($"Read and complete {Workspace.FolderName}/config.json and requests.json, then run: net-anything doctor");
        }

        output.WriteLine("Commit what setup wrote in a commit of its own before you record: record needs a clean working tree.");
        return 0;
    }

    /// <summary>
    /// The file with the tool's section added or refreshed. The tool owns only the text between its markers;
    /// everything else, including the file's line endings and byte order mark, stays as it is.
    /// </summary>
    private static (string Text, bool Bom) Merge(string root, string relativePath, string section)
    {
        var existing = Read(Path.Combine(root, relativePath));
        if (existing is null)
        {
            return (section + "\n", false);
        }

        var (text, bom) = existing.Value;
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        section = section.ReplaceLineEndings(newline);
        var starts = Count(text, Start);
        var ends = Count(text, End);
        var start = text.IndexOf(Start, StringComparison.Ordinal);
        var end = text.IndexOf(End, StringComparison.Ordinal);
        if (starts == 0 && ends == 0)
        {
            var separator = text.Length == 0 ? "" : text.EndsWith(newline, StringComparison.Ordinal) ? newline : newline + newline;
            return (text + separator + section + newline, bom);
        }

        // Replacing between markers that do not pair up could delete text that was never the tool's.
        return starts == 1 && ends == 1 && end > start
            ? (text[..start] + section + text[(end + End.Length)..], bom)
            : throw new ToolException($"{relativePath} has net-anything markers that do not pair up (one start, one end, in that order). Fix them by hand; nothing was written.");
    }

    private static int Count(string text, string marker) => text.Split(marker).Length - 1;

    private static (string Text, bool Bom)? Read(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var bytes = File.ReadAllBytes(path);
        var bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        return (Encoding.UTF8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)), bom);
    }

    private static void Write(TextWriter output, string root, string relativePath, (string Text, bool Bom) wanted)
    {
        var path = Path.Combine(root, relativePath);
        var existing = Read(path);
        if (existing?.Text == wanted.Text)
        {
            output.WriteLine($"unchanged  {relativePath}");
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, wanted.Text, new UTF8Encoding(wanted.Bom));
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            throw new ToolException($"{relativePath} could not be written: {error.Message}");
        }

        output.WriteLine($"{(existing is null ? "created" : "updated")}  {relativePath}");
    }
}
