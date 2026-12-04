using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace NetAnything;

/// <summary>
/// Drives a desktop app through its windows: starts it once, performs each step's action through the UI host, waits
/// until the windows and everything watched stop changing, and records the window tree; at the end asks it to close.
/// </summary>
public static partial class AppRun
{
    private sealed record UiReply(bool Ok, string[]? Lines, string? Error);

    private static async Task<RunResult> RunDesktopAsync(Workspace workspace, Config config, IReadOnlyDictionary<string, string>? appEnvironment, IReadOnlyList<Exchange>? storedAnswers)
    {
        // The steps are checked first, so that a mistake in them is reported on any machine.
        var requests = workspace.Requests;
        if (!OperatingSystem.IsWindows())
        {
            throw new ToolException("A desktop app is driven through Windows UI Automation; record and gate it on Windows.");
        }

        await BuildAsync(workspace, config, appEnvironment);
        var databases = new Databases(config, appEnvironment, workspace.RepoDirectory);
        await ResetDatabasesAsync(config, databases, workspace.RepoDirectory, appEnvironment);
        await using var standIns = await StandIns.StartAsync(config, storedAnswers);
        var files = new WatchedFiles(workspace.RepoDirectory, config.Files ?? []);
        var printed = new AppOutput();
        Process? app = null;
        Process? ui = null;
        Watched.TryAdd(files, 0);
        try
        {
            var mark = $"<net-anything {Guid.NewGuid():N}> ";
            // The UI host starts first: it notes which window is in front before the app takes it, to give it back.
            ui = StartUiHost(mark, printed);
            var driver = new UiDriver(ui, mark, config);
            await driver.ExpectAsync(null, TimeSpan.FromSeconds(30), "The UI host did not start");
            lock (RestoreGate)
            {
                ThrowIfStopping();
                // Started through the UI host, its windows show without taking the front from the window being used.
                // A relative command is found from its working directory, as from a shell there.
                var command = config.Start!;
                app = Start(command with { Command = "dotnet", Args = [UiHostPath(), "launch", command.Command, .. command.Args ?? []] },
                    config, workspace.RepoDirectory, appEnvironment, standIns.Expand, printed);
                _running = app;
            }

            // NETANYTHING_SCREEN puts the app's windows on another screen than the one being worked on; positions are
            // not compared, so it is a setting of this machine, not of the recording.
            var screenSetting = appEnvironment?.GetValueOrDefault("NETANYTHING_SCREEN") ?? Environment.GetEnvironmentVariable("NETANYTHING_SCREEN");
            int? screen = int.TryParse(screenSetting, out var number) ? number : null;
            var attached = await driver.SendAsync(new { op = "attach", pid = app.Id, window = config.ReadyWindow, timeoutSeconds = config.ReadyTimeoutSeconds, screen }, TimeSpan.FromSeconds(config.ReadyTimeoutSeconds + 15));
            if (!attached.Ok)
            {
                throw new AppStartException($"The desktop app could not be started: {attached.Error}.");
            }

            var effects = new DesktopEffects(config, databases, files, standIns, driver);
            var responses = new List<Response>();
            if (await effects.SettleAsync(app, waitFor: null) is { } startProblem)
            {
                throw new ToolException($"The desktop app did not settle after starting: {startProblem}.");
            }

            responses.Add(effects.Take(new Response(Response.StartStep, 0, new Dictionary<string, string>(), [], null, Call: true)));
            foreach (var step in requests)
            {
                var response = new Response(step.Id, 0, new Dictionary<string, string>(), [], null, Call: true);
                var acted = await driver.SendAsync(new
                {
                    op = "act", step.Click, step.Type, step.Text, step.Select, step.Item, step.Check, step.Uncheck, step.Key, step.Menu,
                    close = step.Close == true, step.Window, step.Name, step.ControlType, timeoutSeconds = config.StepTimeoutSeconds,
                }, TimeSpan.FromSeconds(config.StepTimeoutSeconds + 15));
                if (!acted.Ok)
                {
                    response = response with { Error = acted.Error };
                }
                else if (await effects.SettleAsync(app, step.WaitFor) is { } problem)
                {
                    response = response with { Error = problem };
                }

                if (app.HasExited && step.Close != true)
                {
                    throw new ToolException($"The desktop app exited with code {app.ExitCode} during step '{step.Id}'.");
                }

                responses.Add(effects.Take(response));
            }

            // Asked to close, the app may ask a question first ("save changes?"); that is behaviour too.
            var end = new Response(Response.EndStep, 0, new Dictionary<string, string>(), [], null, Call: true);
            if (!app.HasExited)
            {
                var closed = await driver.SendAsync(new { op = "close" }, TimeSpan.FromSeconds(config.StepTimeoutSeconds));
                end = closed.Ok ? end : end with { Error = closed.Error };
                await effects.SettleAsync(app, waitFor: null);
            }

            responses.Add(effects.Take(end));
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
                foreach (var process in new[] { app, ui }.OfType<Process>())
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(entireProcessTree: true);
                            process.WaitForExit(5000);
                        }
                    }
                    catch (Exception error) when (error is InvalidOperationException or AggregateException or System.ComponentModel.Win32Exception)
                    {
                        // It could not be stopped; the other one is, and the folders are put back regardless.
                    }
                }

                if (Watched.TryRemove(files, out _))
                {
                    files.Restore();
                }
            }

            app?.Dispose();
            ui?.Dispose();
        }
    }

    private static string UiHostPath()
    {
        var host = Path.Combine(AppContext.BaseDirectory, "uihost", "net-anything-uihost.dll");
        return File.Exists(host) ? host : throw new ToolException("The UI host is missing from this installation of the tool.");
    }

    private static Process StartUiHost(string mark, AppOutput printed)
    {
        var host = UiHostPath();
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(host);
        start.Environment["NETANYTHING_UIHOST_MARK"] = mark;
        start.Environment["DOTNET_NOLOGO"] = "1";
        var process = Process.Start(start) ?? throw new ToolException("The UI host did not start.");
        // What the host reports when it fails is shown with the app's last lines.
        process.ErrorDataReceived += (_, line) => printed.Keep(line.Data);
        process.BeginErrorReadLine();
        return process;
    }

    /// <summary>Talks to the UI host: one JSON request per line, one marked reply per line.</summary>
    private sealed class UiDriver(Process host, string mark, Config config)
    {
        private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

        public async Task ExpectAsync(object? request, TimeSpan timeout, string failure)
        {
            if (request is not null)
            {
                await host.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, Json));
            }

            if (await ReadLineAsync(host, mark, timeout) is null)
            {
                throw new ToolException(failure + ".");
            }
        }

        public async Task<UiReply> SendAsync(object request, TimeSpan timeout)
        {
            await host.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, Json));
            await host.StandardInput.FlushAsync();
            var line = await ReadLineAsync(host, mark, timeout);
            return line is null
                ? throw new ToolException($"The UI host did not answer within {timeout.TotalSeconds} seconds.")
                : JsonSerializer.Deserialize<UiReply>(line, Json)!;
        }

        public async Task<IReadOnlyList<string>> SnapshotAsync()
        {
            var reply = await SendAsync(new { op = "snapshot" }, TimeSpan.FromSeconds(config.StepTimeoutSeconds));
            return reply.Ok ? reply.Lines ?? [] : throw new ToolException($"The app's windows could not be read: {reply.Error}.");
        }
    }

    /// <summary>What a desktop app shows and changes: its window tree, databases, the watched folders and calls to stand-ins.</summary>
    private sealed class DesktopEffects(Config config, Databases databases, WatchedFiles files, StandIns standIns, UiDriver driver)
    {
        private Databases.State _state = Databases.Empty;
        private IReadOnlyList<string> _tree = [];

        /// <summary>
        /// Waits until nothing has changed for the quiet period, or until an element with the automation id
        /// <paramref name="waitFor"/> shows; the reason when that does not happen within stepTimeoutSeconds.
        /// </summary>
        public async Task<string?> SettleAsync(Process app, string? waitFor)
        {
            var deadline = DateTime.UtcNow.AddSeconds(config.StepTimeoutSeconds);
            var last = await FingerprintAsync(app);
            var quietSince = DateTime.UtcNow;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(150);
                var now = await FingerprintAsync(app);
                if (now != last)
                {
                    last = now;
                    quietSince = DateTime.UtcNow;
                }
                else if ((DateTime.UtcNow - quietSince).TotalMilliseconds >= config.Quiet
                    && (waitFor is null || _tree.Any(line => line.Contains("#" + waitFor + " ", StringComparison.Ordinal) || line.EndsWith("#" + waitFor, StringComparison.Ordinal))))
                {
                    return null;
                }
            }

            return waitFor is null
                ? $"the app did not settle within {config.StepTimeoutSeconds} seconds: something kept changing"
                : $"no element #{waitFor} appeared within {config.StepTimeoutSeconds} seconds";
        }

        private async Task<string> FingerprintAsync(Process app)
        {
            _tree = app.HasExited ? [] : await driver.SnapshotAsync();
            string database;
            try
            {
                database = databases.Any ? string.Join('\n', Databases.Changes(_state, databases.Read())) : "";
            }
            catch (ToolException problem)
            {
                database = problem.Message;
            }

            return string.Join('\u0001', string.Join('\n', _tree), database, files.Fingerprint(),
                standIns.Any ? standIns.PendingCalls.ToString(System.Globalization.CultureInfo.InvariantCulture) : "");
        }

        /// <summary>The step's answer: the window tree as last read while settling, and what changed since the previous step.</summary>
        public Response Take(Response response)
        {
            if (databases.Any)
            {
                var now = databases.Read();
                response = response with { Database = Databases.Changes(_state, now) };
                _state = now;
            }

            return response with
            {
                Body = string.Join('\n', _tree),
                Files = files.TakeChanges(),
                Outgoing = standIns.Any ? standIns.TakeCalls() : null,
            };
        }
    }
}
