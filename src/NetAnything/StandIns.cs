using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace NetAnything;

/// <param name="Upstream">Base URL of the real service. Only <c>record</c> contacts it, once.</param>
public sealed record StandInConfig(string Name, string Upstream);

/// <summary>One answer of a real service, stored so that later runs do not need the service.</summary>
/// <param name="RequestSha256">Hash of the request body the answer was given to, so that several calls to one address get their own answers.</param>
public sealed record Exchange(
    string StandIn,
    string Method,
    string Path,
    int Status,
    SortedDictionary<string, string> Headers,
    string? Body = null,
    string? BodyBase64 = null,
    string? RequestSha256 = null);

/// <summary>
/// Local HTTP servers that take the place of the services the app calls. The app is pointed at them through
/// the <c>{standIn:name}</c> placeholder. In capture mode a call is passed on to the real service and its
/// answer kept; in replay mode the kept answer is returned and the real service is never contacted.
/// Either way every call the app makes is noted, because what an app sends is part of its behaviour.
/// </summary>
public sealed class StandIns : IAsyncDisposable
{
    /// <summary>Marks a call the stand-in could not answer; a run that contains it says nothing about the app.</summary>
    public const string NoAnswer = " (no recorded answer)";

    // Credentials must not reach a committed file; framing headers would be wrong on replay.
    private static readonly string[] ResponseHeadersNotStored =
        ["set-cookie", "authorization", "transfer-encoding", "content-length", "content-encoding", "connection", "keep-alive", "date", "server"];

    // Named in a call line by themselves, or added by the HTTP stack and different between framework versions.
    private static readonly string[] RequestHeadersNotListed =
    [
        "host", "authorization", "content-type", "content-length", "transfer-encoding", "connection", "expect",
        "accept-encoding", "user-agent", "traceparent", "tracestate", "baggage", "request-id", "correlation-context",
    ];

    private readonly List<WebApplication> _servers = [];
    private readonly Dictionary<string, string> _urls = [];
    private readonly System.Threading.Lock _gate = new();
    private readonly List<string> _calls = [];
    private readonly List<Exchange> _captured = [];
    private readonly List<string> _unreachable = [];
    private readonly Dictionary<string, List<Exchange>>? _answers;
    private readonly HttpClient _client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        // Answers are stored readable; a compressed body could not be read before it is committed.
        AutomaticDecompression = DecompressionMethods.All,
    })
    { Timeout = TimeSpan.FromSeconds(60) };

    private StandIns(IReadOnlyList<Exchange>? replay)
    {
        _answers = replay?.GroupBy(Key).ToDictionary(group => group.Key, group => group.ToList());
    }

    public bool Any => _servers.Count > 0;

    /// <summary>Answers of the real services, in the order they were asked for. Empty in replay mode.</summary>
    public IReadOnlyList<Exchange> Captured
    {
        get
        {
            lock (_gate)
            {
                return [.. _captured];
            }
        }
    }

    /// <summary>Real services that did not answer during capture.</summary>
    public IReadOnlyList<string> Unreachable
    {
        get
        {
            lock (_gate)
            {
                return [.. _unreachable.Distinct()];
            }
        }
    }

    /// <param name="replay">Stored answers to serve, or null to capture from the real services.</param>
    public static async Task<StandIns> StartAsync(Config config, IReadOnlyList<Exchange>? replay)
    {
        var standIns = new StandIns(replay);
        try
        {
            foreach (var standIn in config.StandIns ?? [])
            {
                if (!Uri.TryCreate(standIn.Upstream, UriKind.Absolute, out var upstream) || upstream.Scheme is not ("http" or "https"))
                {
                    throw new ToolException($"The upstream of stand-in '{standIn.Name}' must be an http or https address.");
                }

                if (standIns._urls.ContainsKey(standIn.Name))
                {
                    throw new ToolException($"The stand-in name '{standIn.Name}' is used more than once.");
                }

                // An empty builder reads no settings: nothing in the target repo or the environment can move the
                // stand-in off the loopback address.
                var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
                builder.WebHost.UseKestrelCore().UseUrls("http://127.0.0.1:0");
                var server = builder.Build();
                server.Run(context => standIns.HandleAsync(standIn, context));
                await server.StartAsync();
                standIns._servers.Add(server);
                standIns._urls[standIn.Name] = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            }
        }
        catch
        {
            await standIns.DisposeAsync();
            throw;
        }

        return standIns;
    }

    /// <summary>Replaces <c>{standIn:name}</c> by the address of that stand-in.</summary>
    public string Expand(string value)
    {
        foreach (var (name, url) in _urls)
        {
            value = value.Replace($"{{standIn:{name}}}", url);
        }

        return value.Contains("{standIn:", StringComparison.Ordinal)
            ? throw new ToolException($"'{value}' names a stand-in that is not listed under standIns in {Workspace.FolderName}/config.json.")
            : value;
    }

    /// <summary>The calls the app made since the last time this was asked, one line each, in the order they arrived.</summary>
    /// <summary>How many calls arrived since the last <see cref="TakeCalls"/>, without taking them.</summary>
    public int PendingCalls
    {
        get
        {
            lock (_gate)
            {
                return _calls.Count;
            }
        }
    }

    public IReadOnlyList<string> TakeCalls()
    {
        lock (_gate)
        {
            string[] calls = [.. _calls];
            _calls.Clear();
            return calls;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers)
        {
            await server.StopAsync();
            await server.DisposeAsync();
        }

        _client.Dispose();
    }

    private async Task HandleAsync(StandInConfig standIn, HttpContext context)
    {
        using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer);
        var requestBody = buffer.ToArray();
        var requestHash = requestBody.Length > 0 ? Convert.ToHexStringLower(SHA256.HashData(requestBody)) : null;
        var path = context.Request.Path + context.Request.QueryString;

        // Header names are behaviour (a dropped API key header breaks the real call); their values may be secrets.
        var headers = context.Request.Headers.Keys.Select(name => name.ToLowerInvariant()).Except(RequestHeadersNotListed).Order(StringComparer.Ordinal).ToList();
        var call = $"{standIn.Name} {context.Request.Method.ToUpperInvariant()} {path}"
            + $" authorization={(context.Request.Headers.ContainsKey("Authorization") ? "present" : "absent")}"
            + (headers.Count > 0 ? $" headers={string.Join(',', headers)}" : "")
            + (context.Request.ContentType is { } contentType ? $" content-type={contentType.Split(';')[0].Trim().ToLowerInvariant()}" : "")
            + (requestBody.Length > 0 ? $" body={Describe(requestBody)}" : "");

        Exchange? answer;
        if (_answers is null)
        {
            lock (_gate)
            {
                // The line is noted before the real service is asked, so that concurrent calls keep their arrival order.
                _calls.Add(call);
            }

            answer = await AskRealServiceAsync(standIn, context, path, requestBody, requestHash);
        }
        else
        {
            lock (_gate)
            {
                // Prefer the answer given to the same request body; otherwise the next one for that address.
                var remaining = _answers.GetValueOrDefault(Key(standIn.Name, context.Request.Method, path));
                answer = remaining?.FirstOrDefault(candidate => candidate.RequestSha256 == requestHash) ?? remaining?.FirstOrDefault();
                remaining?.Remove(answer!);
                _calls.Add(answer is null ? call + NoAnswer : call);
            }
        }

        if (answer is null)
        {
            context.Response.StatusCode = _answers is null ? StatusCodes.Status502BadGateway : 599;
            return;
        }

        context.Response.StatusCode = answer.Status;
        foreach (var (name, value) in answer.Headers)
        {
            // A redirect back to the real service would take the app past the stand-in.
            context.Response.Headers[name] = name == "location" && value.StartsWith(standIn.Upstream.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
                ? _urls[standIn.Name] + value[standIn.Upstream.TrimEnd('/').Length..]
                : value;
        }

        var body = answer.Body is not null ? Encoding.UTF8.GetBytes(answer.Body) : Convert.FromBase64String(answer.BodyBase64 ?? "");
        if (body.Length > 0 && !HttpMethods.IsHead(context.Request.Method))
        {
            await context.Response.Body.WriteAsync(body);
        }
    }

    private async Task<Exchange?> AskRealServiceAsync(StandInConfig standIn, HttpContext context, string path, byte[] requestBody, string? requestHash)
    {
        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), standIn.Upstream.TrimEnd('/') + path);
            if (requestBody.Length > 0 || context.Request.ContentType is not null)
            {
                request.Content = new ByteArrayContent(requestBody);
            }

            foreach (var header in context.Request.Headers.Where(header => header.Key.ToLowerInvariant() is not ("host" or "accept-encoding" or "content-length")))
            {
                // The real call needs the app's credentials; they are passed on but never stored.
                if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                {
                    request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
                }
            }

            using var response = await _client.SendAsync(request);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            var headers = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var header in response.Headers.Concat(response.Content.Headers).Where(header => !ResponseHeadersNotStored.Contains(header.Key.ToLowerInvariant())))
            {
                headers[header.Key.ToLowerInvariant()] = string.Join(", ", header.Value);
            }

            var text = TryDecode(bytes);
            var exchange = new Exchange(standIn.Name, context.Request.Method.ToUpperInvariant(), path, (int)response.StatusCode, headers,
                text, text is null ? Convert.ToBase64String(bytes) : null, requestHash);
            lock (_gate)
            {
                _captured.Add(exchange);
            }

            return exchange;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidOperationException or ArgumentException or FormatException)
        {
            lock (_gate)
            {
                // The address may carry a user name and password; only host and port are named.
                var upstream = new Uri(standIn.Upstream);
                _unreachable.Add($"{standIn.Name} ({upstream.Scheme}://{upstream.Host}:{upstream.Port})");
            }

            return null;
        }
    }

    private static string Key(Exchange exchange) => Key(exchange.StandIn, exchange.Method, exchange.Path);

    private static string Key(string standIn, string method, string path) => $"{standIn} {method.ToUpperInvariant()} {path}";

    private static string Describe(byte[] body) =>
        TryDecode(body) is { } text ? text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n") : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(body));

    private static string? TryDecode(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
