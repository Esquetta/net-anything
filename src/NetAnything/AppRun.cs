using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace NetAnything;

/// <summary>Starts the app as a fresh process, replays the request list against it, and stops it.</summary>
public static partial class AppRun
{
    /// <param name="Captured">Answers the real services gave during this run; empty unless the run was a capture.</param>
    public sealed record RunResult(IReadOnlyList<Response> Responses, IReadOnlyList<Exchange> Captured);

    public static readonly string[] DefaultHeaders =
    [
        "content-type", "location", "cache-control", "pragma", "www-authenticate", "allow",
        "x-frame-options", "content-security-policy", "strict-transport-security",
    ];

    /// <param name="changedApp">True for a gate or probe run: the app is started with <c>startAfter</c> when the config has one.</param>
    /// <param name="storedAnswers">Answers the stand-ins serve; null makes them ask the real services and keep what they say.</param>
    public static async Task<RunResult> ReplayAsync(
        Workspace workspace,
        IReadOnlyDictionary<string, string>? appEnvironment,
        IReadOnlyList<Exchange>? storedAnswers,
        bool changedApp = false)
    {
        // A ported app (for example .NET Framework to .NET) is a different project with a different start command.
        // Both commands are written before the change and locked with the recording.
        var config = workspace.Config;
        if (changedApp && config.StartAfter is not null)
        {
            config = config with { Start = config.StartAfter };
        }

        if (config.IsConsole)
        {
            return await RunConsoleAsync(workspace, config, appEnvironment, storedAnswers);
        }

        if (config.IsWorker)
        {
            return await RunWorkerAsync(workspace, config, appEnvironment, storedAnswers);
        }

        if (config.IsLibrary)
        {
            return await RunLibraryAsync(workspace, config, appEnvironment, storedAnswers, changedApp);
        }

        if (config.IsDesktop)
        {
            return await RunDesktopAsync(workspace, config, appEnvironment, storedAnswers);
        }

        var requests = workspace.Requests;
        var databases = new Databases(config, appEnvironment, workspace.RepoDirectory);
        RequireNothingListening(config);
        await ResetDatabasesAsync(config, databases, workspace.RepoDirectory, appEnvironment);
        await using var standIns = await StandIns.StartAsync(config, storedAnswers);
        var printed = new AppOutput();
        using var process = Start(config.Start!, config, workspace.RepoDirectory, appEnvironment, standIns.Expand, printed);
        _running = process;
        try
        {
            await WaitUntilReadyAsync(process, config);
            var responses = await SendAllAsync(config, requests, databases, standIns);
            // If our process is gone, something else answered: its answers say nothing about this code.
            if (process.HasExited)
            {
                throw new ToolException($"The app exited with code {process.ExitCode} while the requests were running.");
            }

            if (standIns.Unreachable.Count > 0)
            {
                throw new ToolException($"The real service could not be reached: {string.Join(", ", standIns.Unreachable)}. It is needed once, while recording.");
            }

            return new RunResult(responses, standIns.Captured);
        }
        catch (ToolException failure)
        {
            // The reason an app misbehaves is usually in what it printed, not in what the tool can see.
            if (process.HasExited)
            {
                process.WaitForExit();
            }

            failure.AppOutput = printed.Lines();
            throw;
        }
        finally
        {
            _running = null;
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    /// <summary>
    /// What is kept of the app's output to explain a failed run: the first lines that look like errors, with the
    /// lines that follow them, and the last few lines whatever they are. An app logs far more than fits, and the
    /// line that explains a failure is rarely among the last ones.
    /// </summary>
    private sealed partial class AppOutput
    {
        private const int ErrorLinesKept = 24;
        private const int LastLinesKept = 8;
        private const int LinesAfterAnError = 3;

        private readonly System.Threading.Lock _gate = new();
        private readonly List<string> _errors = [];
        private readonly Queue<string> _last = new();
        private int _following;

        public void Keep(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            line = line.Length > 300 ? line[..300] + " ..." : line;
            lock (_gate)
            {
                var looksLikeAnError = LooksLikeAnError().IsMatch(line);
                if (_errors.Count < ErrorLinesKept && (looksLikeAnError || (_following > 0 && char.IsWhiteSpace(line[0]))))
                {
                    // An app that retries logs the same error many times; once is enough.
                    if (!_errors.Contains(line))
                    {
                        _errors.Add(line);
                    }

                    _following = looksLikeAnError ? LinesAfterAnError : _following - 1;
                    return;
                }

                _following = 0;
                _last.Enqueue(line);
                if (_last.Count > LastLinesKept)
                {
                    _last.Dequeue();
                }
            }
        }

        public IReadOnlyList<string> Lines()
        {
            lock (_gate)
            {
                return _errors.Count > 0 && _last.Count > 0 ? [.. _errors, "...", .. _last] : [.. _errors, .. _last];
            }
        }

        [GeneratedRegex(@"^(fail|crit|fatal)\b|\berror\b|exception|unhandled", RegexOptions.IgnoreCase)]
        private static partial Regex LooksLikeAnError();
    }

    private static Process? _running;

    /// <summary>Stops the app the tool started. Called when the tool itself is interrupted, so that the app does not keep its port.</summary>
    public static void KillRunningApp()
    {
        StopAndRestore(() =>
        {
            try
            {
                var running = _running;
                running?.Kill(entireProcessTree: true);
                // Files it still holds open could not be put back.
                running?.WaitForExit(2000);
            }
            catch (Exception error) when (error is InvalidOperationException or AggregateException or System.ComponentModel.Win32Exception)
            {
                // It had already exited, or part of its tree could not be stopped; the folders are put back regardless.
            }
        });
    }

    // An app left running on the address would answer instead of the code under test.
    private static void RequireNothingListening(Config config)
    {
        if (!IsAddressFree(config))
        {
            throw new ToolException($"Something is already answering on {config.BaseUrl}. Stop it; the tool starts the app itself.");
        }
    }

    /// <summary>True when nothing listens on the port the app is going to use.</summary>
    public static bool IsAddressFree(Config config)
    {
        if (!Uri.TryCreate(config.BaseUrl, UriKind.Absolute, out var address))
        {
            throw new ToolException($"baseUrl '{config.BaseUrl}' is not an address.");
        }

        try
        {
            using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, address.Port);
            probe.Start();
            return true;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }
    }

    // Two runs can only be compared when both start from the same data; only the user knows how to get there.
    private static async Task ResetDatabasesAsync(Config config, Databases databases, string repoDirectory, IReadOnlyDictionary<string, string>? appEnvironment)
    {
        if (!databases.Any)
        {
            return;
        }

        if (config.ResetDatabase is null)
        {
            throw new ToolException($"{Workspace.FolderName}/config.json lists databases but has no resetDatabase command. Without it two runs cannot start from the same data.");
        }

        using var reset = Start(config.ResetDatabase, config, repoDirectory, appEnvironment, value => value);
        await reset.WaitForExitAsync();
        if (reset.ExitCode != 0)
        {
            throw new ToolException($"The resetDatabase command exited with code {reset.ExitCode}.");
        }
    }

    // A relative path to a program is found from the command's working directory, as from a shell there; the system
    // would look from the tool's own. A bare name such as "dotnet" is left to PATH.
    private static string FromWorkingDirectory(string command, string workingDirectory) =>
        !Path.IsPathRooted(command) && command.AsSpan().IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) >= 0
            ? Path.GetFullPath(Path.Combine(workingDirectory, command))
            : command;

    /// <summary>
    /// Replaces <c>{repo}</c> in an environment value by the folder of the repository, so that a config can point the
    /// app at a folder inside whichever checkout it is run from (a profile folder, a data folder). Done to the value as
    /// the config has it, before a captured value is filled in: what a program printed is never read as a token.
    /// </summary>
    private static string ExpandRepo(string value, string repoDirectory) =>
        value.Replace("{repo}", Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoDirectory)), StringComparison.Ordinal);

    private static Process Start(StartConfig command, Config config, string repoDirectory, IReadOnlyDictionary<string, string>? appEnvironment, Func<string, string> expandStandIns, AppOutput? printed = null, Action<string>? onLine = null)
    {
        string Expand(string value) => expandStandIns(value.Replace("{baseUrl}", config.BaseUrl ?? ""));

        var workingDirectory = Path.GetFullPath(Path.Combine(repoDirectory, command.WorkingDirectory ?? "."));
        var start = new ProcessStartInfo(FromWorkingDirectory(command.Command, workingDirectory))
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // No terminal: a command that asks for confirmation must fail, not wait for an answer.
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in command.Args ?? [])
        {
            start.ArgumentList.Add(Expand(arg));
        }

        // {repo} is for what the config says; what the caller passes in is taken as it is.
        foreach (var (name, value) in (command.Environment ?? []).Select(pair => KeyValuePair.Create(pair.Key, ExpandRepo(pair.Value, repoDirectory))).Concat(appEnvironment ?? new Dictionary<string, string>()))
        {
            start.Environment[name] = Expand(value);
        }

        try
        {
            var process = Process.Start(start) ?? throw new ToolException($"'{command.Command}' did not start.");
            // The output is not part of the recording. It is drained so that a full pipe cannot block the app,
            // and its last lines are kept in memory in case the run fails.
            void Received(string? line)
            {
                printed?.Keep(line);
                if (line is not null)
                {
                    onLine?.Invoke(line);
                }
            }

            process.OutputDataReceived += (_, line) => Received(line.Data);
            process.ErrorDataReceived += (_, line) => Received(line.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.StandardInput.Close();
            return process;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or DirectoryNotFoundException)
        {
            throw new ToolException($"'{command.Command}' could not be started: {error.Message}");
        }
    }

    private static async Task WaitUntilReadyAsync(Process process, Config config)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTime.UtcNow.AddSeconds(config.ReadyTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                throw new AppStartException($"The app could not be started: it exited with code {process.ExitCode} before answering.");
            }

            try
            {
                using var response = await client.GetAsync(config.BaseUrl + config.ReadyPath);
                return;
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
            {
                await Task.Delay(200);
            }
        }

        throw new AppStartException($"The app could not be started: no answer from {config.BaseUrl}{config.ReadyPath} within {config.ReadyTimeoutSeconds} seconds.");
    }

    private static async Task<IReadOnlyList<Response>> SendAllAsync(Config config, RequestStep[] requests, Databases databases, StandIns standIns)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.Add("Accept", "text/html,application/json,*/*");

        // Where a redirect goes is always compared, whatever list of headers the config gives.
        string[] headers = [.. (config.Headers ?? DefaultHeaders).Union(["location"], StringComparer.OrdinalIgnoreCase)];
        var bodies = new Dictionary<string, string>();
        var captured = new Dictionary<string, string>();
        var responses = new List<Response>();
        var state = Databases.Empty;
        if (databases.Any || standIns.Any)
        {
            // What the app stored and whom it called while starting, before any request.
            state = databases.Any ? databases.Read() : state;
            responses.Add(new Response(Response.StartStep, 0, new Dictionary<string, string>(), [], null,
                Database: databases.Any ? Databases.Changes(Databases.Empty, state) : null,
                Outgoing: standIns.Any ? standIns.TakeCalls() : null));
        }

        foreach (var step in requests)
        {
            var response = await SendAsync(client, config.BaseUrl!, step, headers, bodies, captured);
            if (databases.Any)
            {
                // What the request left behind is part of its behaviour.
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

        if (standIns.Any && responses.Count > 0)
        {
            // A call the app makes just after answering the last request would otherwise never be seen.
            await Task.Delay(300);
            responses[^1] = responses[^1] with { Outgoing = [.. responses[^1].Outgoing ?? [], .. standIns.TakeCalls()] };
        }

        if (databases.Any)
        {
            var numbered = Databases.NumberGuids([.. responses.Select(response => response.Database ?? [])]);
            return [.. responses.Select((response, index) => response with { Database = numbered[index] })];
        }

        return responses;
    }

    private static async Task<Response> SendAsync(
        HttpClient client,
        string baseUrl,
        RequestStep step,
        string[] headers,
        Dictionary<string, string> bodies,
        Dictionary<string, string> captured)
    {
        Response Failed(string error) => new(step.Id, 0, new Dictionary<string, string>(), [], null, Error: error);

        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(step.Method!), baseUrl + Fill(step.Path!, captured));
            if (step.Form is not null || step.AntiforgeryFrom is not null)
            {
                var form = (step.Form ?? []).ToDictionary(field => field.Key, field => Fill(field.Value, captured));
                if (step.AntiforgeryFrom is not null)
                {
                    var token = AntiforgeryToken().Match(bodies.GetValueOrDefault(step.AntiforgeryFrom, ""));
                    if (!token.Success)
                    {
                        return Failed(NoTokenIn(step.AntiforgeryFrom));
                    }

                    form["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value);
                }

                request.Content = new FormUrlEncodedContent(form);
            }

            if (step.Body is not null)
            {
                if (request.Content is not null)
                {
                    return Failed("the step has both a form and a body; a request can only carry one");
                }

                request.Content = new StringContent(Fill(step.Body, captured), System.Text.Encoding.UTF8);
                request.Content.Headers.Remove("Content-Type");
                // A body is JSON unless the step's headers say otherwise.
                if (step.Headers?.Keys.Any(name => name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) != true)
                {
                    request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=utf-8");
                }
            }

            foreach (var (name, value) in step.Headers ?? [])
            {
                // A header belongs either to the request or to its body; the wrong place refuses it.
                if (!request.Headers.TryAddWithoutValidation(name, Fill(value, captured)))
                {
                    request.Content?.Headers.TryAddWithoutValidation(name, Fill(value, captured));
                }
            }

            using var response = await client.SendAsync(request);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            var kept = response.Headers.Concat(response.Content.Headers)
                .Where(header => headers.Contains(header.Key, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(header => header.Key.ToLowerInvariant(), header => string.Join(", ", header.Value));
            var cookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToArray() : [];

            string? body = null, hash = null;
            try
            {
                body = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
                bodies[step.Id] = body;
            }
            catch (DecoderFallbackException)
            {
                hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            }

            foreach (var (name, pattern) in step.Capture ?? [])
            {
                var match = Regex.Match(body ?? "", pattern);
                if (!match.Success || match.Groups.Count < 2)
                {
                    return Failed($"capture '{name}' found nothing in the response") with { Status = (int)response.StatusCode };
                }

                captured[name] = match.Groups[1].Value;
            }

            return new Response(step.Id, (int)response.StatusCode, kept, cookies, body, hash);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or KeyNotFoundException or UriFormatException or FormatException or ArgumentException or InvalidOperationException)
        {
            return Failed(error is KeyNotFoundException ? error.Message : error.GetType().Name);
        }
    }

    private static string Fill(string template, Dictionary<string, string> captured) =>
        Placeholder().Replace(template, match => captured.TryGetValue(match.Groups[1].Value, out var value)
            ? value
            : throw new KeyNotFoundException(NotCaptured(match.Groups[1].Value)));

    /// <summary>The error of a step that uses a value no earlier step captured.</summary>
    public static string NotCaptured(string name) => $"'{name}' was not captured by an earlier step";

    /// <summary>The error of a form step whose token page held no anti-forgery token.</summary>
    public static string NoTokenIn(string stepId) => $"no anti-forgery token in the response of step '{stepId}'";

    [GeneratedRegex(@"name=""__RequestVerificationToken""[^>]*value=""([^""]+)""")]
    private static partial Regex AntiforgeryToken();

    [GeneratedRegex(@"\{\{(\w+)\}\}")]
    private static partial Regex Placeholder();
}
