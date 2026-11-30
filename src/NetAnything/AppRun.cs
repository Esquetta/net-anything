using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace NetAnything;

/// <summary>Starts the app as a fresh process, replays the request list against it, and stops it.</summary>
public static partial class AppRun
{
    public static readonly string[] DefaultHeaders =
    [
        "content-type", "location", "cache-control", "pragma", "www-authenticate", "allow",
        "x-frame-options", "content-security-policy", "strict-transport-security",
    ];

    public static async Task<IReadOnlyList<Response>> ReplayAsync(
        Workspace workspace,
        IReadOnlyDictionary<string, string>? appEnvironment)
    {
        var config = workspace.Config;
        var requests = workspace.Requests;
        RequireNothingListening(config);
        using var process = Start(config, workspace.RepoDirectory, appEnvironment);
        try
        {
            await WaitUntilReadyAsync(process, config);
            var responses = await SendAllAsync(config, requests);
            // If our process is gone, something else answered: its answers say nothing about this code.
            return process.HasExited
                ? throw new ToolException($"The app exited with code {process.ExitCode} while the requests were running.")
                : responses;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    // An app left running on the address would answer instead of the code under test.
    private static void RequireNothingListening(Config config)
    {
        var address = new Uri(config.BaseUrl);
        try
        {
            using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, address.Port);
            probe.Start();
        }
        catch (System.Net.Sockets.SocketException)
        {
            throw new ToolException($"Something is already answering on {config.BaseUrl}. Stop it; the tool starts the app itself.");
        }
    }

    private static Process Start(Config config, string repoDirectory, IReadOnlyDictionary<string, string>? appEnvironment)
    {
        string Expand(string value) => value.Replace("{baseUrl}", config.BaseUrl);

        var start = new ProcessStartInfo(config.Start.Command)
        {
            WorkingDirectory = Path.GetFullPath(Path.Combine(repoDirectory, config.Start.WorkingDirectory ?? ".")),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in config.Start.Args ?? [])
        {
            start.ArgumentList.Add(Expand(arg));
        }

        foreach (var (name, value) in (config.Start.Environment ?? []).Concat(appEnvironment ?? new Dictionary<string, string>()))
        {
            start.Environment[name] = Expand(value);
        }

        try
        {
            var process = Process.Start(start) ?? throw new ToolException($"The app could not be started: '{config.Start.Command}' did not start.");
            // The app's output is not part of the recording; drain it so a full pipe cannot block the app.
            process.OutputDataReceived += (_, _) => { };
            process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or DirectoryNotFoundException)
        {
            throw new ToolException($"The app could not be started: {error.Message}");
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
                throw new ToolException($"The app could not be started: it exited with code {process.ExitCode} before answering.");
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

        throw new ToolException($"The app could not be started: no answer from {config.BaseUrl}{config.ReadyPath} within {config.ReadyTimeoutSeconds} seconds.");
    }

    private static async Task<IReadOnlyList<Response>> SendAllAsync(Config config, RequestStep[] requests)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.Add("Accept", "text/html,application/json,*/*");

        var headers = config.Headers ?? DefaultHeaders;
        var bodies = new Dictionary<string, string>();
        var captured = new Dictionary<string, string>();
        var responses = new List<Response>();
        foreach (var step in requests)
        {
            responses.Add(await SendAsync(client, config.BaseUrl, step, headers, bodies, captured));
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
            using var request = new HttpRequestMessage(new HttpMethod(step.Method), baseUrl + Fill(step.Path, captured));
            if (step.Form is not null || step.AntiforgeryFrom is not null)
            {
                var form = (step.Form ?? []).ToDictionary(field => field.Key, field => Fill(field.Value, captured));
                if (step.AntiforgeryFrom is not null)
                {
                    var token = AntiforgeryToken().Match(bodies.GetValueOrDefault(step.AntiforgeryFrom, ""));
                    if (!token.Success)
                    {
                        return Failed($"no anti-forgery token in the response of step '{step.AntiforgeryFrom}'");
                    }

                    form["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value);
                }

                request.Content = new FormUrlEncodedContent(form);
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
                    return Failed($"capture '{name}' found nothing in the response");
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
            : throw new KeyNotFoundException($"'{match.Groups[1].Value}' was not captured by an earlier step"));

    [GeneratedRegex(@"name=""__RequestVerificationToken""[^>]*value=""([^""]+)""")]
    private static partial Regex AntiforgeryToken();

    [GeneratedRegex(@"\{\{(\w+)\}\}")]
    private static partial Regex Placeholder();
}
