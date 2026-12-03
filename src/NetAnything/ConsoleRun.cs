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
        var databases = new Databases(config, appEnvironment, workspace.RepoDirectory);
        await ResetDatabasesAsync(config, databases, workspace.RepoDirectory, appEnvironment);
        await using var standIns = await StandIns.StartAsync(config, storedAnswers);
        var files = new WatchedFiles(workspace.RepoDirectory, config.Files ?? []);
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
            files.Restore();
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
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                try
                {
                    await process.StandardInput.WriteAsync(stdin);
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // The program did not read its input; that is its own business.
                }

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(config.StepTimeoutSeconds));
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                    return Failed($"the program did not finish within {config.StepTimeoutSeconds} seconds");
                }

                var output = await stdout;
                foreach (var (name, pattern) in step.Capture ?? [])
                {
                    var match = Regex.Match(output, pattern);
                    if (!match.Success || match.Groups.Count < 2)
                    {
                        return Failed($"capture '{name}' found nothing in the output");
                    }

                    captured[name] = match.Groups[1].Value;
                }

                return new Response(step.Id, process.ExitCode, new Dictionary<string, string>(), [], output, Stderr: await stderr);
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
    /// </summary>
    private sealed class WatchedFiles
    {
        private readonly string _repo;
        private readonly string[] _folders;
        private readonly Dictionary<string, byte[]> _original;
        private readonly HashSet<string> _originalFolders;
        private Dictionary<string, byte[]> _last;

        public WatchedFiles(string repo, string[] folders)
        {
            _repo = repo;
            _folders = [.. folders.Select(folder => Path.GetFullPath(Path.Combine(repo, folder)))];
            _original = Read();
            _originalFolders = [.. _folders.Where(Directory.Exists).SelectMany(folder => Directory.GetDirectories(folder, "*", SearchOption.AllDirectories).Append(folder))];
            _last = _original;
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

        public void Restore()
        {
            var now = Read();
            foreach (var path in now.Keys.Except(_original.Keys))
            {
                File.Delete(Path.Combine(_repo, path));
            }

            foreach (var (path, content) in _original)
            {
                if (!now.TryGetValue(path, out var current) || !current.AsSpan().SequenceEqual(content))
                {
                    var full = Path.Combine(_repo, path);
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    File.WriteAllBytes(full, content);
                }
            }

            // Folders the run created go too, deepest first.
            foreach (var folder in _folders.Where(Directory.Exists)
                .SelectMany(folder => Directory.GetDirectories(folder, "*", SearchOption.AllDirectories).Append(folder))
                .Where(folder => !_originalFolders.Contains(folder))
                .OrderByDescending(folder => folder.Length))
            {
                if (!Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    Directory.Delete(folder);
                }
            }
        }

        private Dictionary<string, byte[]> Read() =>
            _folders.Where(Directory.Exists)
                .SelectMany(folder => Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                .ToDictionary(file => Path.GetRelativePath(_repo, file).Replace('\\', '/'), File.ReadAllBytes);
    }
}
