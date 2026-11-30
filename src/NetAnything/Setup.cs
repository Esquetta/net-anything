namespace NetAnything;

/// <summary>
/// Writes what a coding agent needs to work with the gate: the rules, a skill with the workflow, and starter
/// files for a repository that has no recording yet. Running it again only refreshes its own sections.
/// </summary>
public static class Setup
{
    private const string Start = "<!-- net-anything:start -->";
    private const string End = "<!-- net-anything:end -->";

    private const string AgentRules = Start + """

        ## Behaviour gate (net-anything)

        `.netanything/` holds a recording of how this app behaves: the answers to a fixed list of requests, and, when configured, what each request leaves in the database and which calls it makes to other services. When you change, upgrade or refactor the app:

        1. The work is done when `net-anything gate` exits 0. A green build and passing tests are not enough.
        2. Do not edit anything in `.netanything/`, and do not run `net-anything record` after you have changed the app. The gate refuses both.
        3. When the gate fails, read the differing lines and fix the app. Do not change the requests, the scrub rules or the tests to make it pass, and do not remove or skip tests.
        4. If you believe a difference is harmless (for example a framework default that changed), stop and report it: which step, which lines, and why. Accepting a difference is the human's decision. It takes a rule with a reason, committed on the base branch, and a new recording of the original code.
        5. Before you report the work as finished, run `net-anything probe` and include its "Caught N of M" line and its MISSED lines in your report. A passing gate only covers what the recorded requests reach.

        If a command fails for a reason that is not about the app, run `net-anything doctor`.

        """ + End;

    private const string ClaudeNote = Start + """

        ## Behaviour gate (net-anything)

        The rules in the "Behaviour gate (net-anything)" section of `AGENTS.md` apply to you. Use the `net-anything` skill for the workflow.

        """ + End;

    private const string Skill = """
        ---
        name: net-anything
        description: Use when upgrading, migrating or refactoring this .NET app, or when asked whether a change kept its behaviour. Covers recording the original behaviour, running the behaviour gate, reading its output and reporting.
        ---

        # net-anything

        `net-anything` records how the running app answers a fixed list of requests and later refuses a change until the app answers the same way. You drive it; it never calls a model. The rules are in the "Behaviour gate (net-anything)" section of `AGENTS.md`; this file is the workflow.

        ## Before you change anything

        1. Run `net-anything doctor`. Fix what it reports before going on.
        2. If doctor says there is no recording yet, make one on the original code (next section). If there is one, go to "After you changed the app".

        ## Making the first recording

        Do this on the base branch, before any change to the app.

        1. Fill in `.netanything/config.json`: a start command that builds and runs the current code (for example `dotnet run --project <web project> --no-launch-profile`), the base URL, and a path that answers once the app is up. Point the app at a test database, never a real one.
        2. Fill in `.netanything/requests.json` with requests that exercise the behaviour that matters: pages, forms, error cases, signed-in flows. A form post that needs an anti-forgery token names the step whose page holds the token in `antiforgeryFrom`.
        3. Run `net-anything record`. It runs the app twice and explains the differences between the runs. If it reports differences no rule explains, make the app deterministic for the recording or tell the human which values vary.
        4. Ask the human to read `.netanything/recording.json` (and `outgoing.json` if present) and to commit `.netanything/` by itself on the base branch. Do not continue before that commit exists.

        ## After you changed the app

        1. Work on a branch. Never touch `.netanything/`.
        2. Run `net-anything gate`. Exit code 0 and `PASS` mean every recorded step still behaves the same.
        3. On `FAIL`, read the output:

        | Output | Meaning | What to do |
        | --- | --- | --- |
        | `=== <step>` with `-`/`+` lines | That step now answers, stores or sends something else. `-` is the recording, `+` is now. | Fix the app. |
        | `(no recorded answer)` | The app made a call to another service that the recording does not contain. | Find why the call changed. |
        | `FAIL: the code is not acceptable` | A test was removed or disabled, or a recorded answer appears as a literal in the code. | Undo that. |
        | `... was changed after recording` or `not part of <branch>` | `.netanything/` was edited, or recorded again on changed code. | Restore `.netanything/` from the base branch. |
        | `The app could not be started` | The app does not build or does not come up. | Fix the build; run `net-anything doctor`. |

        4. If a difference looks harmless, stop and report it to the human with the step and the lines. Do not add scrub rules yourself.

        ## Before you say you are done

        Run `net-anything probe` (add `--in <folder of the app project>` in a repository with several projects). Report its "Caught N of M" line and list the MISSED lines: they are code no recorded request checks, so the gate says nothing about them.

        ## Never

        - Edit, delete or regenerate files in `.netanything/`.
        - Run `net-anything record` on changed code.
        - Remove, skip or empty tests, or change requests, to get a pass.
        - Report success while the gate fails or was not run.
        """;

    private const string StarterConfig = """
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

    private const string StarterRequests = """
        [
          { "id": "home", "method": "GET", "path": "/" }
        ]
        """;

    public static int Run(Workspace workspace, TextWriter output)
    {
        RecordingLock.RequireRepoRoot(workspace.RepoDirectory);
        var root = workspace.RepoDirectory;
        Write(output, root, "AGENTS.md", existing => Merge(existing, AgentRules));
        Write(output, root, "CLAUDE.md", existing => Merge(existing, ClaudeNote));
        Write(output, root, ".claude/skills/net-anything/SKILL.md", _ => Skill + "\n");

        // Starter files are only for a repository that has none; an existing config may be locked by a recording.
        if (workspace.Exists("config.json"))
        {
            output.WriteLine($"kept  {Workspace.FolderName}/ (already set up)");
        }
        else
        {
            Write(output, root, $"{Workspace.FolderName}/config.json", _ => StarterConfig + "\n");
            Write(output, root, $"{Workspace.FolderName}/requests.json", existing => existing ?? StarterRequests + "\n");
            output.WriteLine($"Fill in {Workspace.FolderName}/config.json and requests.json, then run: net-anything doctor");
        }

        return 0;
    }

    // The tool owns only the text between its markers; everything else in the file belongs to the user.
    private static string Merge(string? existing, string section)
    {
        if (existing is null)
        {
            return section + "\n";
        }

        var start = existing.IndexOf(Start, StringComparison.Ordinal);
        var end = existing.IndexOf(End, StringComparison.Ordinal);
        return start >= 0 && end > start
            ? existing[..start] + section + existing[(end + End.Length)..]
            : existing.TrimEnd() + "\n\n" + section + "\n";
    }

    private static void Write(TextWriter output, string root, string relativePath, Func<string?, string> content)
    {
        var path = Path.Combine(root, relativePath);
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        var wanted = content(existing).ReplaceLineEndings("\n");
        if (existing is not null && existing.ReplaceLineEndings("\n") == wanted)
        {
            output.WriteLine($"unchanged  {relativePath}");
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, wanted);
        output.WriteLine($"{(existing is null ? "created" : "updated")}  {relativePath}");
    }
}
