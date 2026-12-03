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
        if (config.Build is not null)
        {
            // dotnet run builds first and prints the build's warnings with the program's output; building separately
            // keeps them out of the recording.
            var printed = new AppOutput();
            using var build = Start(config.Build, config, workspace.RepoDirectory, appEnvironment, value => value, printed);
            _running = build;
            try
            {
                // For a console program readyTimeoutSeconds is how long the build may take.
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

        var databases = new Databases(config, appEnvironment, workspace.RepoDirectory);
        await ResetDatabasesAsync(config, databases, workspace.RepoDirectory, appEnvironment);
        await using var standIns = await StandIns.StartAsync(config, storedAnswers);
        var files = new WatchedFiles(workspace.RepoDirectory, config.Files ?? []);
        _watched = files;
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
            if (Interlocked.Exchange(ref _watched, null) == files)
            {
                files.Restore();
            }
        }
    }

    private static WatchedFiles? _watched;

    /// <summary>Puts back the folders a console run changed. Called when the tool is interrupted: the originals are only in memory.</summary>
    private static void RestoreWatchedFiles()
    {
        var files = Interlocked.Exchange(ref _watched, null);
        try
        {
            files?.Restore();
        }
        catch (ToolException problem)
        {
            Console.Error.WriteLine(problem.Message);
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
        var start = new ProcessStartInfo(command.Command)
        {
            WorkingDirectory = Path.GetFullPath(Path.Combine(repoDirectory, command.WorkingDirectory ?? ".")),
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
            foreach (var arg in (command.Args ?? []).Select(expandStandIns).Concat((step.Args ?? []).Select(arg => Fill(arg, captured))))
            {
                start.ArgumentList.Add(arg);
            }

            foreach (var (name, value) in (command.Environment ?? []).Select(pair => (pair.Key, expandStandIns(pair.Value)))
                .Concat((step.Environment ?? []).Select(pair => (pair.Key, expandStandIns(Fill(pair.Value, captured)))))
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

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new ToolException($"'{command.Command}' did not start.");
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or DirectoryNotFoundException)
        {
            throw new AppStartException($"'{command.Command}' could not be started: {error.Message}");
        }

        using (process)
        {
            _running = process;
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
            _folders = [.. folders.Select(folder => Path.GetFullPath(Path.Combine(_repo, folder))).Distinct(StringComparer.OrdinalIgnoreCase)];
            foreach (var folder in _folders)
            {
                // The folder, or a folder on the way to it, must not itself lead somewhere else.
                for (var part = folder; part.Length > _repo.Length; part = Path.GetDirectoryName(part)!)
                {
                    if (IsLink(part))
                    {
                        throw new ToolException($"{Path.GetRelativePath(_repo, part)} is a link. List folders that are inside the repository, not links to elsewhere.");
                    }
                }
            }

            _original = Read();
            _originalFolders = [.. Entries().Where(entry => entry.Kind == EntryKind.Folder).Select(entry => entry.Path)];
            _originalLinks = [.. Entries().Where(entry => entry.Kind == EntryKind.Link).Select(entry => entry.Path)];
            _last = _original;
        }

        private enum EntryKind { File, Folder, Link }

        private static bool IsLink(string path) =>
            (File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

        // Everything in the folders, without going into links. Overlapping folders yield an entry once.
        private IEnumerable<(string Path, EntryKind Kind)> Entries()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>(_folders.Where(Directory.Exists));
            while (pending.TryPop(out var folder))
            {
                if (!seen.Add(folder))
                {
                    continue;
                }

                yield return (folder, EntryKind.Folder);
                foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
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

        public IReadOnlyList<string>? TakeChanges()
        {
            if (_folders.Length == 0)
            {
                return null;
            }

            var now = Read();
            var changes = new List<string>();
            foreach (var path in _last.Keys.Union(now.Keys).Order(StringComparer.Ordinal))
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
            foreach (var link in Entries().Where(entry => entry.Kind == EntryKind.Link && !_originalLinks.Contains(entry.Path)).Select(entry => entry.Path).ToList())
            {
                Try(link, () =>
                {
                    if (Directory.Exists(link))
                    {
                        Directory.Delete(link);
                    }
                    else
                    {
                        File.Delete(link);
                    }
                });
            }

            var now = Read();
            foreach (var path in now.Keys.Except(_original.Keys))
            {
                Try(Path.Combine(_repo, path), () => File.Delete(Path.Combine(_repo, path)));
            }

            foreach (var (path, content) in _original)
            {
                if (!now.TryGetValue(path, out var current) || !current.AsSpan().SequenceEqual(content))
                {
                    var full = Path.Combine(_repo, path);
                    Try(full, () =>
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                        File.WriteAllBytes(full, content);
                    });
                }
            }

            // Folders the run created go too, deepest first.
            foreach (var folder in Entries().Where(entry => entry.Kind == EntryKind.Folder && !_originalFolders.Contains(entry.Path))
                .Select(entry => entry.Path).OrderByDescending(folder => folder.Length).ToList())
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
                throw new ToolException($"These files could not be put back as they were before the run: {string.Join(", ", failed)}. Restore them from git or your backup.");
            }
        }

        private Dictionary<string, byte[]> Read() =>
            Entries().Where(entry => entry.Kind == EntryKind.File)
                .ToDictionary(entry => Path.GetRelativePath(_repo, entry.Path).Replace('\\', '/'), entry => File.ReadAllBytes(entry.Path));
    }
}
