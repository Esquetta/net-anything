using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace NetAnything;

/// <summary>Runs a console program once per step and records what each run did.</summary>
public static partial class AppRun
{
    private static async Task<RunResult> RunConsoleAsync(Workspace workspace, Config config, IReadOnlyDictionary<string, string>? appEnvironment, IReadOnlyList<Exchange>? storedAnswers)
    {
        var requests = workspace.Requests;
        await BuildAsync(workspace, config, appEnvironment);
        var databases = new Databases(config, appEnvironment, workspace.RepoDirectory);
        await ResetDatabasesAsync(config, databases, workspace.RepoDirectory, appEnvironment);
        await using var standIns = await StandIns.StartAsync(config, storedAnswers);
        var files = new WatchedFiles(workspace.RepoDirectory, config.Files ?? []);
        Watched.TryAdd(files, 0);
        try
        {
            var responses = new List<Response>();
            var state = Databases.Empty;
            if (databases.Any)
            {
                // What the program starts with, before any run.
                state = databases.Read();
                responses.Add(new Response(Response.StartStep, 0, new Dictionary<string, string>(), [], null, Database: Databases.Changes(Databases.Empty, state)));
            }

            var captured = new Dictionary<string, string>();
            foreach (var step in requests)
            {
                var response = await RunStepAsync(config, workspace.RepoDirectory, step, appEnvironment, standIns.Expand, captured) with { Files = files.TakeChanges() };
                if (databases.Any)
                {
                    var now = databases.Read();
                    response = response with { Database = Databases.Changes(state, now) };
                    state = now;
                }

                if (standIns.Any)
                {
                    response = response with { Outgoing = standIns.TakeCalls() };
                }

                responses.Add(response);
            }

            if (standIns.Unreachable.Count > 0)
            {
                throw new ToolException($"The real service could not be reached: {string.Join(", ", standIns.Unreachable)}. It is needed once, while recording.");
            }

            if (databases.Any)
            {
                var numbered = Databases.NumberGuids([.. responses.Select(response => response.Database ?? [])]);
                responses = [.. responses.Select((response, index) => response with { Database = numbered[index] })];
            }

            return new RunResult(responses, standIns.Captured);
        }
        finally
        {
            // The next run, and the user's working tree, must find the folders as they were.
            lock (RestoreGate)
            {
                if (Watched.TryRemove(files, out _))
                {
                    files.Restore();
                }
            }
        }
    }

    // Every run under way puts its own folders back; on Ctrl+C the handler takes them all. A set, not one field:
    // the tool's own tests run several at once in one process.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<WatchedFiles, byte> Watched = new();
    private static volatile bool _stopping;

    private static void ThrowIfStopping()
    {
        if (_stopping)
        {
            throw new ToolException("The tool was interrupted.");
        }
    }

    // Held while a run starts a program and while folders are put back: the Ctrl+C handler waits for a restore that
    // is under way instead of letting the process end halfway through it, and no program starts during one.
    private static readonly object RestoreGate = new();

    /// <summary>Stops the running program and puts back the folders a console run changed. Called when the tool is interrupted: the originals are only in memory.</summary>
    private static void StopAndRestore(Action kill)
    {
        lock (RestoreGate)
        {
            _stopping = true;
            try
            {
                kill();
            }
            finally
            {
                try
                {
                    foreach (var files in Watched.Keys)
                    {
                        if (Watched.TryRemove(files, out _))
                        {
                            files.Restore();
                        }
                    }
                }
                catch (Exception problem)
                {
                    Console.Error.WriteLine(problem.Message);
                }
            }
        }
    }

    // dotnet run builds first and prints the build's warnings with the program's output; building separately keeps
    // them out of the recording. readyTimeoutSeconds is how long the build may take.
    private static async Task BuildAsync(Workspace workspace, Config config, IReadOnlyDictionary<string, string>? appEnvironment)
    {
        if (config.Build is null)
        {
            return;
        }

        var printed = new AppOutput();
        using var build = Start(config.Build, config, workspace.RepoDirectory, appEnvironment, value => value, printed);
        _running = build;
        try
        {
            await build.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(config.ReadyTimeoutSeconds));
        }
        catch (TimeoutException)
        {
            build.Kill(entireProcessTree: true);
            throw new AppStartException($"The program could not be built: the build command did not finish within {config.ReadyTimeoutSeconds} seconds (readyTimeoutSeconds).") { AppOutput = printed.Lines() };
        }
        finally
        {
            _running = null;
        }

        if (build.ExitCode != 0)
        {
            throw new AppStartException($"The program could not be built: the build command exited with code {build.ExitCode}.") { AppOutput = printed.Lines() };
        }
    }

    private static async Task<Response> RunStepAsync(
        Config config,
        string repoDirectory,
        RequestStep step,
        IReadOnlyDictionary<string, string>? appEnvironment,
        Func<string, string> expandStandIns,
        Dictionary<string, string> captured)
    {
        Response Failed(string error) => new(step.Id, 0, new Dictionary<string, string>(), [], null, Error: error, Stderr: "");

        var command = config.Start;
        var workingDirectory = Path.GetFullPath(Path.Combine(repoDirectory, command!.WorkingDirectory ?? "."));
        var start = new ProcessStartInfo(FromWorkingDirectory(command.Command, workingDirectory))
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        string stdin;
        try
        {
            foreach (var arg in (command.Args ?? []).Select(expandStandIns).Concat(step.ArgStrings.Select(arg => Fill(arg, captured))))
            {
                start.ArgumentList.Add(arg);
            }

            foreach (var (name, value) in (command.Environment ?? []).Select(pair => (pair.Key, ExpandRepo(expandStandIns(pair.Value), repoDirectory)))
                .Concat((step.Environment ?? []).Select(pair => (pair.Key, ExpandRepo(expandStandIns(Fill(pair.Value, captured)), repoDirectory))))
                .Concat((appEnvironment ?? new Dictionary<string, string>()).Select(pair => (pair.Key, pair.Value))))
            {
                start.Environment[name] = value;
            }

            stdin = Fill(step.Stdin ?? "", captured);
        }
        catch (KeyNotFoundException missing)
        {
            return Failed(missing.Message);
        }

        // A run is a fresh process; .NET's own first-run messages must not become part of what it printed.
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

        // Once the tool is interrupted no new run may start: it would write while the folders are being put back.
        Process process;
        lock (RestoreGate)
        {
            ThrowIfStopping();
            try
            {
                process = Process.Start(start) ?? throw new ToolException($"'{command.Command}' did not start.");
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or DirectoryNotFoundException)
            {
                throw new AppStartException($"'{command.Command}' could not be started: {error.Message}");
            }

            _running = process;
        }

        using (process)
        {
            try
            {
                // One limit for the whole run: writing input the program never reads, waiting for it, and reading
                // output that a child it left behind may keep open.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(config.StepTimeoutSeconds));
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                string output, errors;
                try
                {
                    try
                    {
                        await process.StandardInput.WriteAsync(stdin.AsMemory(), timeout.Token);
                        process.StandardInput.Close();
                    }
                    catch (IOException)
                    {
                        // The program exited without reading all its input; that is its own business.
                    }

                    await process.WaitForExitAsync(timeout.Token);
                    output = await stdout;
                    errors = await stderr;
                }
                catch (OperationCanceledException)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                    return Failed($"the program did not finish within {config.StepTimeoutSeconds} seconds");
                }

                foreach (var (name, pattern) in step.Capture ?? [])
                {
                    var match = Regex.Match(output, pattern);
                    if (!match.Success || match.Groups.Count < 2)
                    {
                        return Failed($"capture '{name}' found nothing in the output");
                    }

                    captured[name] = match.Groups[1].Value;
                }

                return new Response(step.Id, process.ExitCode, new Dictionary<string, string>(), [], output, Stderr: errors);
            }
            finally
            {
                _running = null;
            }
        }
    }

    /// <summary>
    /// The folders a console program writes to. Each step's changes are read as lines: a text file line by line, any
    /// other file by its SHA-256, a deleted file by name. <see cref="Restore"/> puts back what was there before the run.
    /// Links (symbolic links, junctions) are never followed, read or written through: a program could point one at
    /// files outside the repository, and putting the folder back would then delete or overwrite those.
    /// </summary>
    private sealed class WatchedFiles
    {
        private readonly string _repo;
        private readonly string[] _folders;
        private readonly Dictionary<string, byte[]> _original;
        private readonly HashSet<string> _originalFolders;
        private readonly HashSet<string> _originalLinks;
        private Dictionary<string, byte[]> _last;

        public WatchedFiles(string repo, string[] folders)
        {
            _repo = Path.GetFullPath(repo);
            // Without a trailing separator: on Linux "out/" makes the system follow a link that "out" would show.
            _repo = Path.TrimEndingDirectorySeparator(_repo);
            _folders = [.. folders.Select(folder => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(_repo, folder)))).Distinct(StringComparer.OrdinalIgnoreCase)];
            foreach (var folder in _folders)
            {
                if (LeadsElsewhere(folder))
                {
                    throw new ToolException($"{Path.GetRelativePath(_repo, folder)} is, or is inside, a link. List folders that are inside the repository, not links to elsewhere.");
                }
            }

            var (original, unreadable) = Read();
            if (unreadable.Count > 0)
            {
                throw new ToolException($"These files could not be read before the run: {string.Join(", ", unreadable)}.");
            }

            _original = original;
            _originalFolders = [.. Entries().Where(entry => entry.Kind == EntryKind.Folder).Select(entry => entry.Path)];
            _originalLinks = [.. Entries().Where(entry => entry.Kind == EntryKind.Link).Select(entry => entry.Path)];
            _last = _original;
        }

        private enum EntryKind { File, Folder, Link }

        // A symbolic link or a junction, also one whose target is gone. Read without following it.
        private static bool IsLink(string path)
        {
            var info = new FileInfo(path);
            try
            {
                return info.LinkTarget is not null || ((int)info.Attributes != -1 && info.Attributes.HasFlag(FileAttributes.ReparsePoint));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Something there that cannot even be inspected is treated as a link: never entered, never written through.
                return true;
            }
        }

        // True when the path, or a folder between it and the repository, is a link: writing there could land elsewhere.
        private bool LeadsElsewhere(string path)
        {
            for (var part = path; part.Length > _repo.Length; part = Path.GetDirectoryName(part)!)
            {
                if (IsLink(part))
                {
                    return true;
                }
            }

            return false;
        }

        // Everything in the folders, without going into links. A listed folder the program replaced with a link is
        // itself a link entry. Overlapping folders yield an entry once. A folder that cannot be listed is added to
        // <paramref name="unlisted"/> and skipped, so that it cannot stop the rest.
        private IEnumerable<(string Path, EntryKind Kind)> Entries(List<string>? unlisted = null)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>();
            foreach (var folder in _folders)
            {
                if (LeadsElsewhere(folder))
                {
                    if (IsLink(folder) && seen.Add(folder))
                    {
                        yield return (folder, EntryKind.Link);
                    }
                }
                else if (Directory.Exists(folder))
                {
                    pending.Push(folder);
                }
            }

            while (pending.TryPop(out var folder))
            {
                if (!seen.Add(folder))
                {
                    continue;
                }

                yield return (folder, EntryKind.Folder);
                string[] children;
                try
                {
                    children = Directory.GetFileSystemEntries(folder);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    unlisted?.Add(Path.GetRelativePath(_repo, folder).Replace('\\', '/') + "/");
                    continue;
                }

                foreach (var entry in children)
                {
                    if (IsLink(entry))
                    {
                        if (seen.Add(entry))
                        {
                            yield return (entry, EntryKind.Link);
                        }
                    }
                    else if (Directory.Exists(entry))
                    {
                        pending.Push(entry);
                    }
                    else if (seen.Add(entry))
                    {
                        yield return (entry, EntryKind.File);
                    }
                }
            }
        }

        /// <summary>A cheap summary of the folders (names, sizes, write times), to see whether anything is still changing.</summary>
        public string Fingerprint()
        {
            var parts = new List<string>();
            foreach (var (path, kind) in Entries(parts))
            {
                if (kind == EntryKind.File)
                {
                    var info = new FileInfo(path);
                    parts.Add(info.Exists ? $"{path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : path);
                }
                else
                {
                    parts.Add($"{path}|{kind}");
                }
            }

            return string.Join('\n', parts);
        }

        public IReadOnlyList<string>? TakeChanges()
        {
            if (_folders.Length == 0)
            {
                return null;
            }

            var (now, unreadable) = Read();
            var changes = unreadable.Select(path => $"{path} could not be read").ToList();
            foreach (var path in _last.Keys.Union(now.Keys).Except(unreadable).Order(StringComparer.Ordinal))
            {
                var before = _last.GetValueOrDefault(path);
                var after = now.GetValueOrDefault(path);
                if (after is null)
                {
                    changes.Add($"{path} deleted");
                }
                else if (before is null || !before.AsSpan().SequenceEqual(after))
                {
                    changes.AddRange(Describe(path, after));
                }
            }

            _last = now;
            return changes;
        }

        private static IEnumerable<string> Describe(string path, byte[] content)
        {
            try
            {
                var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(content);
                if (!text.Contains('\0'))
                {
                    var lines = text.Length == 0 ? [""] : text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
                    return lines.Select(line => $"{path}: {line}");
                }
            }
            catch (DecoderFallbackException)
            {
                // Not text.
            }

            return [$"{path} sha256 {Convert.ToHexStringLower(SHA256.HashData(content))}"];
        }

        /// <summary>Puts every file back. A file that cannot be put back does not stop the others; all are named at the end.</summary>
        public void Restore()
        {
            var failed = new List<string>();
            void Try(string path, Action action)
            {
                try
                {
                    action();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failed.Add(Path.GetRelativePath(_repo, path));
                }
            }

            // Links the run made are removed as links; what they point to is never touched.
            var entries = new List<(string Path, EntryKind Kind)>();
            Try(_repo, () => entries = [.. Entries(failed)]);
            foreach (var link in entries.Where(entry => entry.Kind == EntryKind.Link && !_originalLinks.Contains(entry.Path)).Select(entry => entry.Path))
            {
                Try(link, () =>
                {
                    // A junction or folder link on Windows goes with Directory.Delete; elsewhere any link is unlinked.
                    var attributes = new FileInfo(link).Attributes;
                    if (OperatingSystem.IsWindows() && (int)attributes != -1 && attributes.HasFlag(FileAttributes.Directory))
                    {
                        Directory.Delete(link);
                    }
                    else
                    {
                        File.Delete(link);
                    }
                });
            }

            var (now, unreadable) = Read();
            failed.AddRange(unreadable);
            foreach (var path in now.Keys.Except(_original.Keys))
            {
                var full = Path.Combine(_repo, path);
                Try(full, () => WithoutLinks(full, () => File.Delete(full)));
            }

            foreach (var (path, content) in _original)
            {
                if (!unreadable.Contains(path) && (!now.TryGetValue(path, out var current) || !current.AsSpan().SequenceEqual(content)))
                {
                    var full = Path.Combine(_repo, path);
                    Try(full, () => WithoutLinks(full, () =>
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                        // A new file moved into place, not the old one written over: the program may have made it a
                        // hard link to a file outside the repository, and a failed write must not leave nothing.
                        var temporary = full + ".net-anything-restore";
                        File.WriteAllBytes(temporary, content);
                        File.Move(temporary, full, overwrite: true);
                    }));
                }
            }

            // Folders the run created go too, deepest first.
            entries = [];
            Try(_repo, () => entries = [.. Entries(failed)]);
            foreach (var folder in entries.Where(entry => entry.Kind == EntryKind.Folder && !_originalFolders.Contains(entry.Path))
                .Select(entry => entry.Path).OrderByDescending(folder => folder.Length))
            {
                Try(folder, () =>
                {
                    if (!Directory.EnumerateFileSystemEntries(folder).Any())
                    {
                        Directory.Delete(folder);
                    }
                });
            }

            if (failed.Count > 0)
            {
                throw new ToolException($"These files could not be put back as they were before the run: {string.Join(", ", failed.Distinct())}. Restore them from git or your backup.");
            }
        }

        // Writing or deleting goes ahead only when nothing between the file and the repository is a link.
        private void WithoutLinks(string path, Action action)
        {
            if (LeadsElsewhere(path))
            {
                throw new IOException($"{path} is behind a link");
            }

            action();
        }

        // Every file in the folders; one that cannot be read (opened by a program that shares it with nobody, or gone)
        // is named instead of stopping the rest. A file a program holds open for writing, such as its log, is read as it is.
        private (Dictionary<string, byte[]> Files, List<string> Unreadable) Read()
        {
            var files = new Dictionary<string, byte[]>();
            var unreadable = new List<string>();
            foreach (var entry in Entries(unreadable).Where(entry => entry.Kind == EntryKind.File))
            {
                var path = Path.GetRelativePath(_repo, entry.Path).Replace('\\', '/');
                try
                {
                    using var file = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var content = new MemoryStream();
                    file.CopyTo(content);
                    files[path] = content.ToArray();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    unreadable.Add(path);
                }
            }

            return (files, unreadable);
        }
    }
}
