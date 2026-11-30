using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace NetAnything;

/// <param name="Upstream">Base URL of the real service. Only <c>record</c> contacts it, once.</param>
public sealed record StandInConfig(string Name, string Upstream);

/// <summary>One answer of a real service, stored so that later runs do not need the service.</summary>
public sealed record Exchange(
    string StandIn,
    string Method,
    string Path,
    int Status,
    SortedDictionary<string, string> Headers,
    string? Body = null,
    string? BodyBase64 = null);

/// <summary>
/// Local HTTP servers that take the place of the services the app calls. The app is pointed at them through
/// the <c>{standIn:name}</c> placeholder. In capture mode a call is passed on to the real service and its
/// answer kept; in replay mode the kept answer is returned and the real service is never contacted.
/// Either way every call the app makes is noted, because what an app sends is part of its behaviour.
/// </summary>
public sealed class StandIns : IAsyncDisposable
{
    // Credentials must not reach a committed file; framing headers would be wrong on replay.
    private static readonly string[] HeadersNotStored =
        ["set-cookie", "authorization", "proxy-authenticate", "www-authenticate", "transfer-encoding", "content-length", "connection", "keep-alive", "date", "server"];

    private readonly List<WebApplication> _servers = [];
    private readonly Dictionary<string, string> _urls = [];
    private readonly System.Threading.Lock _gate = new();
    private readonly List<string> _calls = [];
    private readonly List<Exchange> _captured = [];
    private readonly List<string> _unreachable = [];
    private readonly Dictionary<string, Queue<Exchange>>? _answers;
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(60) };

    private StandIns(IReadOnlyList<Exchange>? replay)
    {
        _answers = replay?.GroupBy(Key).ToDictionary(group => group.Key, group => new Queue<Exchange>(group));
    }

    public bool Any => _servers.Count > 0;

    /// <summary>Answers of the real services, in the order they were given. Empty in replay mode.</summary>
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
        foreach (var standIn in config.StandIns ?? [])
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var server = builder.Build();
            server.Run(context => standIns.HandleAsync(standIn, context));
            await server.StartAsync();
            standIns._servers.Add(server);
            standIns._urls[standIn.Name] = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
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

        return value;
    }

    /// <summary>The calls the app made since the last time this was asked, one line each.</summary>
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
        var path = context.Request.Path + context.Request.QueryString;
        var call = $"{standIn.Name} {context.Request.Method} {path} authorization={(context.Request.Headers.ContainsKey("Authorization") ? "present" : "absent")}"
            + (requestBody.Length > 0 ? $" body={Describe(requestBody)}" : "");

        Exchange? answer;
        if (_answers is null)
        {
            answer = await AskRealServiceAsync(standIn, context, path, requestBody);
        }
        else
        {
            lock (_gate)
            {
                // The nth call to an address gets the nth recorded answer; a call beyond the recording gets none.
                answer = _answers.GetValueOrDefault(Key(standIn.Name, context.Request.Method, path)) is { Count: > 0 } queue ? queue.Dequeue() : null;
            }
        }

        lock (_gate)
        {
            _calls.Add(answer is null && _answers is not null ? call + " (no recorded answer)" : call);
        }

        if (answer is null)
        {
            context.Response.StatusCode = _answers is null ? StatusCodes.Status502BadGateway : 599;
            return;
        }

        context.Response.StatusCode = answer.Status;
        foreach (var (name, value) in answer.Headers)
        {
            context.Response.Headers[name] = value;
        }

        await context.Response.Body.WriteAsync(answer.Body is not null ? Encoding.UTF8.GetBytes(answer.Body) : Convert.FromBase64String(answer.BodyBase64 ?? ""));
    }

    private async Task<Exchange?> AskRealServiceAsync(StandInConfig standIn, HttpContext context, string path, byte[] requestBody)
    {
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), standIn.Upstream.TrimEnd('/') + path);
        if (requestBody.Length > 0 || context.Request.ContentType is not null)
        {
            request.Content = new ByteArrayContent(requestBody);
        }

        foreach (var header in context.Request.Headers.Where(header => !header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)))
        {
            // The real call needs the app's credentials; they are passed on but never stored.
            if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
            {
                request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
        }

        try
        {
            using var response = await _client.SendAsync(request);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            var headers = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var header in response.Headers.Concat(response.Content.Headers).Where(header => !HeadersNotStored.Contains(header.Key.ToLowerInvariant())))
            {
                headers[header.Key.ToLowerInvariant()] = string.Join(", ", header.Value);
            }

            var text = TryDecode(bytes);
            var exchange = new Exchange(standIn.Name, context.Request.Method, path, (int)response.StatusCode, headers,
                text, text is null ? Convert.ToBase64String(bytes) : null);
            lock (_gate)
            {
                _captured.Add(exchange);
            }

            return exchange;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            lock (_gate)
            {
                _unreachable.Add($"{standIn.Name} ({standIn.Upstream})");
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
