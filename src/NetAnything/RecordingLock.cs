namespace NetAnything;

/// <summary>
/// Ties a recording to the commit it was made from, so that a gate cannot be passed by
/// editing the recording or by recording again on the changed app.
/// The anchor is the base branch: the recording must be committed there, and nothing after it may touch it.
/// </summary>
public static class RecordingLock
{
    private const string OutsideRecordingFolder = ":(exclude)" + Workspace.FolderName;

    /// <summary>Checks that the code about to be recorded is exactly one commit, and returns that commit.</summary>
    public static string BaseCommitForRecording(Workspace workspace)
    {
        var repo = workspace.RepoDirectory;
        RequireRepoRoot(repo);
        if (Git(repo, "status", "--porcelain", "--untracked-files=all", "--", ".", OutsideRecordingFolder).Length > 0)
        {
            throw new ToolException($"There are uncommitted changes outside {Workspace.FolderName}/. Commit or stash them, then record.");
        }

        return Git(repo, "rev-parse", "HEAD");
    }

    /// <summary>
    /// Throws unless the recording is the untouched one made from the original code.
    /// Returns a line naming the branch and commit the recording is anchored to, for the gate's output.
    /// </summary>
    public static string Verify(Workspace workspace, string? baseBranch)
    {
        var repo = workspace.RepoDirectory;
        RequireRepoRoot(repo);
        var recorded = workspace.Lock;
        if (recorded.BaseCommit is null || recorded.Files is null)
        {
            throw new ToolException($"{Workspace.FolderName}/lock.json is incomplete. Record again on the original code.");
        }

        foreach (var (file, hash) in workspace.HashLockedFiles())
        {
            if (!recorded.Files.ContainsKey(file))
            {
                throw new ToolException($"{Workspace.FolderName}/lock.json was written by an older version of the tool. Record again on the original code.");
            }

            if (recorded.Files.GetValueOrDefault(file) != hash)
            {
                throw new ToolException($"{Workspace.FolderName}/{file} was changed after recording. Restore it; the recording is not yours to edit.");
            }
        }

        if (Git(repo, "status", "--porcelain", "--untracked-files=all", "--", Workspace.FolderName).Length > 0)
        {
            throw new ToolException($"There are uncommitted changes in {Workspace.FolderName}/. Commit the recording by itself first.");
        }

        var lastTouched = Git(repo, "log", "-1", "--format=%H", "--", Workspace.FolderName);
        if (NetAnything.Git.Run(repo, "diff", "--quiet", recorded.BaseCommit, lastTouched, "--", ".", OutsideRecordingFolder).ExitCode != 0)
        {
            throw new ToolException($"{Workspace.FolderName}/ must be committed by itself, directly on the code it was recorded from.");
        }

        // Without this, a consistent recording of the changed behaviour could be committed on the upgrade branch.
        var branch = baseBranch ?? DefaultBaseBranch(repo);
        if (NetAnything.Git.Run(repo, "merge-base", "--is-ancestor", lastTouched, branch).ExitCode != 0)
        {
            throw new ToolException(
                $"{Workspace.FolderName}/ was last changed in commit {Short(lastTouched)}, which is not part of {branch}. "
                + $"Record on the original code and commit it on {branch}; a branch that changes the app must not touch {Workspace.FolderName}/.");
        }

        return $"Recording from commit {Short(recorded.BaseCommit)}, anchored to {branch}.";
    }

    // Git pathspecs are relative to the current folder: from a subfolder the checks would only see part of the repo.
    private static void RequireRepoRoot(string repo)
    {
        var inside = NetAnything.Git.Run(repo, "rev-parse", "--show-prefix");
        if (inside.ExitCode != 0)
        {
            throw new ToolException("This is not a git repository; the recording is tied to a commit.");
        }

        if (inside.Output.Length > 0)
        {
            throw new ToolException($"{Workspace.FolderName}/ must be at the root of the git repository. Run the tool from there.");
        }
    }

    private static string DefaultBaseBranch(string repo)
    {
        foreach (var candidate in new[] { "origin/HEAD", "main", "master" })
        {
            if (NetAnything.Git.Run(repo, "rev-parse", "--verify", "--quiet", candidate + "^{commit}").ExitCode == 0)
            {
                return candidate;
            }
        }

        throw new ToolException("Could not find the base branch (origin/HEAD, main or master). Pass it with --base.");
    }

    private static string Short(string commit) => commit[..Math.Min(8, commit.Length)];

    /// <summary>Runs a git command that must succeed; a failing check must never read as "nothing to report".</summary>
    private static string Git(string directory, params string[] args)
    {
        var (exitCode, output) = NetAnything.Git.Run(directory, args);
        return exitCode == 0 ? output : throw new ToolException($"git {args[0]} failed in {directory}.");
    }
}
