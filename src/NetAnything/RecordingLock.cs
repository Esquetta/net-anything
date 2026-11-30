namespace NetAnything;

/// <summary>
/// Ties a recording to the commit it was made from, so that a gate cannot be passed by
/// editing the recording or by recording again on the changed app.
/// </summary>
public static class RecordingLock
{
    private const string OutsideRecordingFolder = ":(exclude)" + Workspace.FolderName;

    /// <summary>Checks that the code about to be recorded is exactly one commit, and returns that commit.</summary>
    public static string BaseCommitForRecording(Workspace workspace)
    {
        var repo = workspace.RepoDirectory;
        if (Git(repo, "rev-parse", "--is-inside-work-tree").ExitCode != 0)
        {
            throw new ToolException("record needs a git repository: the recording is tied to a commit.");
        }

        if (Git(repo, "status", "--porcelain", "--", ".", OutsideRecordingFolder).Output.Length > 0)
        {
            throw new ToolException($"There are uncommitted changes outside {Workspace.FolderName}/. Commit or stash them, then record.");
        }

        var head = Git(repo, "rev-parse", "HEAD");
        return head.ExitCode == 0 ? head.Output : throw new ToolException("record needs at least one commit.");
    }

    /// <summary>Throws unless the recording is the untouched one made from the original code.</summary>
    public static void Verify(Workspace workspace, string? baseBranch)
    {
        var repo = workspace.RepoDirectory;
        var recorded = workspace.Lock;

        foreach (var (file, hash) in workspace.HashLockedFiles())
        {
            if (recorded.Files.GetValueOrDefault(file) != hash)
            {
                throw new ToolException($"{Workspace.FolderName}/{file} was changed after recording. Restore it; the recording is not yours to edit.");
            }
        }

        if (Git(repo, "status", "--porcelain", "--", Workspace.FolderName).Output.Length > 0)
        {
            throw new ToolException($"There are uncommitted changes in {Workspace.FolderName}/. Commit the recording by itself first.");
        }

        var lastTouched = Git(repo, "log", "-1", "--format=%H", "--", Workspace.FolderName).Output;
        if (Git(repo, "diff", "--quiet", recorded.BaseCommit, lastTouched, "--", ".", OutsideRecordingFolder).ExitCode != 0)
        {
            throw new ToolException($"{Workspace.FolderName}/ must be committed by itself, directly on the code it was recorded from.");
        }

        var branch = baseBranch ?? DefaultBaseBranch(repo);
        if (Git(repo, "merge-base", "--is-ancestor", recorded.BaseCommit, branch).ExitCode != 0)
        {
            throw new ToolException(
                $"The recording was made on commit {recorded.BaseCommit[..Math.Min(8, recorded.BaseCommit.Length)]}, which is not part of {branch}. "
                + "Record on the original code, not on the changed app.");
        }
    }

    private static string DefaultBaseBranch(string repo)
    {
        foreach (var candidate in new[] { "origin/HEAD", "main", "master" })
        {
            if (Git(repo, "rev-parse", "--verify", "--quiet", candidate + "^{commit}").ExitCode == 0)
            {
                return candidate;
            }
        }

        throw new ToolException("Could not find the base branch (origin/HEAD, main or master). Pass it with --base.");
    }

    private static (int ExitCode, string Output) Git(string directory, params string[] args) => NetAnything.Git.Run(directory, args);
}
