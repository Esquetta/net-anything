using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace NetAnything;

/// <summary>
/// Runs a worker service through the steps: starts it once, sets it going with each step's trigger, waits until it
/// is done, and records what it stored, wrote and called; at the end asks it to stop and records that too.
/// </summary>
public static partial class AppRun
{
    private static async Task<RunResult> RunWorkerAsync(Workspace workspace, Config config, IReadOnlyDictionary<string, string>? appEnvironment, IReadOnlyList<Exchange>? storedAnswers)
    {
        var requests = workspace.Requests;
        await BuildAsync(workspace, config, appEnvironment);
        if (config.BaseUrl is not null)
        {
            RequireNothingListening(config);
        }

        var databases = new Databases(config, appEnvironment, workspace.RepoDirectory);
        await ResetDatabasesAsync(config, databases, workspace.RepoDirectory, appEnvironment);
        await using var standIns = await StandIns.StartAsync(config, storedAnswers);
        var files = new WatchedFiles(workspace.RepoDirectory, config.Files ?? []);
        var log = new WorkerLog();
        var printed = new AppOutput();
        Process? process = null;
        Watched.TryAdd(files, 0);
        try
        {
            lock (RestoreGate)
            {
                ThrowIfStopping();
                // A tool started by a harness that ignores Ctrl+C would pass that on, and the worker could not be stopped gently.
                WorkerSignal.AllowCtrlC();
                process = Start(config.Start!, config, workspace.RepoDirectory, appEnvironment, standIns.Expand, printed, log.Add);
                _running = process;
            }

            await WaitForReadyLogAsync(process, log, config);
            var effects = new Effects(config, databases, files, standIns, log);

            // What the worker did on its own while starting.
            var responses = new List<Response>();
            if (!await effects.SettleAsync(process, waitForLog: null))
            {
                throw new ToolException($"The worker did not settle within {config.StepTimeoutSeconds} seconds after starting: something kept changing.");
            }

            responses.Add(effects.Take(new Response(Response.StartStep, 0, new Dictionary<string, string>(), [], null)));

            using var handler = new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(config.StepTimeoutSeconds) };
            client.DefaultRequestHeaders.Add("Accept", "text/html,application/json,*/*");
            string[] headers = [.. (config.Headers ?? DefaultHeaders).Union(["location"], StringComparer.OrdinalIgnoreCase)];
            var bodies = new Dictionary<string, string>();
            var captured = new Dictionary<string, string>();
            foreach (var step in requests)
            {
                var response = step.Run is not null
                    ? await TriggerAsync(config, workspace.RepoDirectory, step, appEnvironment, standIns.Expand, captured)
                    : await SendAsync(client, config.BaseUrl!, step, headers, bodies, captured);
                if (response.Error is null && !await effects.SettleAsync(process, step.WaitForLog))
                {
                    response = response with
                    {
                        Error = step.WaitForLog is null
                            ? $"the worker did not settle within {config.StepTimeoutSeconds} seconds: something kept changing"
                            : $"no log line matching '{step.WaitForLog}' within {config.StepTimeoutSeconds} seconds",
                    };
                }

                if (process.HasExited)
                {
                    throw new ToolException($"The worker exited with code {process.ExitCode} during step '{step.Id}'.");
                }

                responses.Add(effects.Take(response));
            }

            responses.Add(await StopAsync(process, config, effects));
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
        catch (ToolException failure)
        {
            failure.AppOutput = printed.Lines();
            throw;
        }
        finally
        {
            lock (RestoreGate)
            {
                _running = null;
                try
                {
                    if (process is { HasExited: false })
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(5000);
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or AggregateException or System.ComponentModel.Win32Exception)
                {
                    // Part of its tree could not be stopped; the folders are put back regardless.
                }
                finally
                {
                    if (Watched.TryRemove(files, out _))
                    {
                        files.Restore();
                    }
                }
            }

            process?.Dispose();
        }
    }

    private static async Task WaitForReadyLogAsync(Process process, WorkerLog log, Config config)
    {
        var deadline = DateTime.UtcNow.AddSeconds(config.ReadyTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (log.Contains(config.ReadyLog))
            {
                return;
            }

            if (process.HasExited)
            {
                throw new AppStartException($"The worker could not be started: it exited with code {process.ExitCode} before logging '{config.ReadyLog}'.");
            }

            await Task.Delay(100);
        }

        throw new AppStartException($"The worker did not log '{config.ReadyLog}' within {config.ReadyTimeoutSeconds} seconds. Set readyLog to a line it logs once it is ready.");
    }

    // A step's trigger: a command that sets the worker going. Its own output is not behaviour; a failure is.
    private static async Task<Response> TriggerAsync(
        Config config,
        string repoDirectory,
        RequestStep step,
        IReadOnlyDictionary<string, string>? appEnvironment,
        Func<string, string> expandStandIns,
        Dictionary<string, string> captured)
    {
        Response Failed(string error) => new(step.Id, 0, new Dictionary<string, string>(), [], null, Error: error, Trigger: true);

        var run = step.Run!;
        var workingDirectory = Path.GetFullPath(Path.Combine(repoDirectory, run.WorkingDirectory ?? "."));
        var start = new ProcessStartInfo(FromWorkingDirectory(run.Command, workingDirectory))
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
            foreach (var arg in run.Args ?? [])
            {
                start.ArgumentList.Add(expandStandIns(Fill(arg, captured)));
            }

            foreach (var (name, value) in (run.Environment ?? []).Select(pair => (pair.Key, ExpandRepo(expandStandIns(Fill(pair.Value, captured)), repoDirectory)))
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

        Process trigger;
        try
        {
            trigger = Process.Start(start) ?? throw new ToolException($"'{run.Command}' did not start.");
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or DirectoryNotFoundException)
        {
            return Failed($"the trigger '{run.Command}' could not be started: {error.Message}");
        }

        using (trigger)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(config.StepTimeoutSeconds));
            try
            {
                var stdout = trigger.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = trigger.StandardError.ReadToEndAsync(timeout.Token);
                try
                {
                    await trigger.StandardInput.WriteAsync(stdin.AsMemory(), timeout.Token);
                    trigger.StandardInput.Close();
                }
                catch (IOException)
                {
                    // It did not read its input.
                }

                await trigger.WaitForExitAsync(timeout.Token);
                var output = await stdout;
                var errors = await stderr;
                if (trigger.ExitCode != 0)
                {
                    var last = errors.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "";
                    return Failed($"the trigger '{run.Command}' exited with code {trigger.ExitCode}{(last.Length > 0 ? ": " + last : "")}");
                }

                foreach (var (name, pattern) in step.Capture ?? [])
                {
                    var match = Regex.Match(output, pattern);
                    if (!match.Success || match.Groups.Count < 2)
                    {
                        return Failed($"capture '{name}' found nothing in the trigger's output");
                    }

                    captured[name] = match.Groups[1].Value;
                }
            }
            catch (OperationCanceledException)
            {
                trigger.Kill(entireProcessTree: true);
                return Failed($"the trigger '{run.Command}' did not finish within {config.StepTimeoutSeconds} seconds");
            }
        }

        return new Response(step.Id, 0, new Dictionary<string, string>(), [], null, Trigger: true);
    }

    // Asks the worker to stop as Ctrl+C would and records what it did while stopping.
    private static async Task<Response> StopAsync(Process process, Config config, Effects effects)
    {
        var end = new Response(Response.EndStep, 0, new Dictionary<string, string>(), [], null);
        if (!WorkerSignal.RequestStop(process))
        {
            return effects.Take(end with { Error = "the worker could not be asked to stop" });
        }

        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(config.StepTimeoutSeconds));
        }
        catch (TimeoutException)
        {
            return effects.Take(end with { Error = $"the worker did not stop within {config.StepTimeoutSeconds} seconds of being asked" });
        }

        // Calls it made just before exiting may still be arriving at the stand-ins.
        await Task.Delay(300);
        return effects.Take(end);
    }

    /// <summary>What a worker changes: databases, the watched folders, calls to stand-ins and the log lines the config compares.</summary>
    private sealed class Effects(Config config, Databases databases, WatchedFiles files, StandIns standIns, WorkerLog log)
    {
        private Databases.State _state = Databases.Empty;
        private readonly Regex? _compareLog = config.CompareLog is null ? null : Workspace.LogPattern(config.CompareLog);

        // Log entries before this one belong to earlier steps. Each step takes up to where the last one stopped, so
        // that no entry falls between two steps.
        private int _logMark;

        /// <summary>
        /// Waits until nothing has changed for quietMilliseconds, or until a log line of this step matches
        /// <paramref name="waitForLog"/>; false when that does not happen within stepTimeoutSeconds.
        /// </summary>
        public async Task<bool> SettleAsync(Process process, string? waitForLog)
        {
            var deadline = DateTime.UtcNow.AddSeconds(config.StepTimeoutSeconds);
            if (waitForLog is not null)
            {
                var pattern = Workspace.LogPattern(waitForLog);
                while (DateTime.UtcNow < deadline && !process.HasExited)
                {
                    if (log.Since(_logMark).Any(entry => Matches(pattern, entry)))
                    {
                        return true;
                    }

                    await Task.Delay(100);
                }

                return false;
            }

            var last = Fingerprint();
            var quietSince = DateTime.UtcNow;
            while (DateTime.UtcNow < deadline && !process.HasExited)
            {
                await Task.Delay(200);
                var now = Fingerprint();
                if (now != last)
                {
                    last = now;
                    quietSince = DateTime.UtcNow;
                }
                else if ((DateTime.UtcNow - quietSince).TotalMilliseconds >= config.Quiet)
                {
                    return true;
                }
            }

            return process.HasExited;
        }

        // When log lines are compared, a worker still logging is not done either.
        private string Fingerprint() =>
            string.Join('\u0001', DatabaseFingerprint(), files.Fingerprint(),
                standIns.Any ? standIns.PendingCalls.ToString(System.Globalization.CultureInfo.InvariantCulture) : "",
                _compareLog is null ? "" : log.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // A database the worker has not created yet is a state like any other while waiting; if it stays that way,
        // reading it for the step reports the problem.
        private string DatabaseFingerprint()
        {
            try
            {
                return databases.Any ? string.Join('\n', Databases.Changes(_state, databases.Read())) : "";
            }
            catch (ToolException problem)
            {
                return problem.Message;
            }
        }

        /// <summary>The step's answer with what the worker changed since the previous step.</summary>
        public Response Take(Response response)
        {
            if (databases.Any)
            {
                var now = databases.Read();
                response = response with { Database = Databases.Changes(_state, now) };
                _state = now;
            }

            var entries = log.Since(_logMark);
            _logMark += entries.Count;
            return response with
            {
                Files = files.TakeChanges(),
                Outgoing = standIns.Any ? standIns.TakeCalls() : null,
                Log = _compareLog is null ? null : [.. entries.Where(entry => Matches(_compareLog, entry))],
            };
        }

        private static bool Matches(Regex pattern, string entry)
        {
            try
            {
                return pattern.IsMatch(entry);
            }
            catch (RegexMatchTimeoutException)
            {
                throw new ToolException($"The log pattern '{pattern}' took too long on a line of the worker's log. Make it simpler.");
            }
        }
    }

    /// <summary>
    /// The worker's output, as log entries: a line that starts with white space continues the one before it, as the
    /// default console logger writes "info: Category[0]" and the message on the next, indented line.
    /// </summary>
    private sealed class WorkerLog
    {
        private readonly List<string> _entries = [];
        private readonly System.Threading.Lock _gate = new();

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _entries.Count;
                }
            }
        }

        /// <summary>Grows with every line, continuation lines included, so that a worker still logging is not taken as done.</summary>
        public int Version { get; private set; }

        public void Add(string line)
        {
            lock (_gate)
            {
                Version++;
                if (line.Length > 0 && char.IsWhiteSpace(line[0]) && _entries.Count > 0)
                {
                    _entries[^1] += " | " + line.Trim();
                }
                else if (line.Length > 0)
                {
                    _entries.Add(line);
                }
            }
        }

        public bool Contains(string text)
        {
            lock (_gate)
            {
                return _entries.Any(entry => entry.Contains(text, StringComparison.Ordinal));
            }
        }

        public IReadOnlyList<string> Since(int mark)
        {
            lock (_gate)
            {
                return [.. _entries.Skip(mark)];
            }
        }
    }
}
