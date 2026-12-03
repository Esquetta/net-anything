using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace NetAnything.Tests;

/// <summary>A throwaway git repo whose "app" is the tool's built-in fixture, started as a real process.</summary>
public sealed class TargetRepo : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("net-anything-test-").FullName;

    public string BaseUrl { get; } = $"http://127.0.0.1:{FreePort()}";

    private static string ToolDll => typeof(Cli).Assembly.Location.Replace("\\", "/");

    /// <summary>Starts the unchanged fixture outside the tool, as an agent might leave the original app running.</summary>
    public Process StartStrayApp()
    {
        var start = new ProcessStartInfo("dotnet") { CreateNoWindow = true, UseShellExecute = false };
        start.ArgumentList.Add(ToolDll);
        start.ArgumentList.Add("fixture");
        start.ArgumentList.Add(BaseUrl);
        var process = Process.Start(start)!;
        using var client = new HttpClient();
        for (var attempt = 0; attempt < 100; attempt++)
        {
            try
            {
                client.GetAsync(BaseUrl + "/items").GetAwaiter().GetResult();
                return process;
            }
            catch (HttpRequestException)
            {
                Thread.Sleep(100);
            }
        }

        throw new InvalidOperationException("The stray fixture app did not start.");
    }

    private readonly string? _databaseFile;

    /// <summary>The SQLite file of a repo made with a database, for configs written by a test.</summary>
    public string? DatabaseFile => _databaseFile;

    /// <summary>The address of the "real service" of a repo made with one.</summary>
    public string? UpstreamUrl { get; }

    private readonly Microsoft.AspNetCore.Builder.WebApplication? _upstream;
    private readonly System.Collections.Concurrent.ConcurrentBag<string> _upstreamCalls = [];

    /// <summary>How often the real service behind the stand-in was asked for <paramref name="path"/>.</summary>
    public int UpstreamCalls(string path) => _upstreamCalls.Count(call => call == path);

    public void StopUpstream() => _upstream!.StopAsync().GetAwaiter().GetResult();

    // A stand-in for "someone else's service": every answer is different, and it sets a session cookie.
    private Microsoft.AspNetCore.Builder.WebApplication StartUpstream(string url)
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(url);
        var app = builder.Build();
        var answers = 0;
        app.Run(async context =>
        {
            _upstreamCalls.Add(context.Request.Path);
            context.Response.Headers.Append("Set-Cookie", "session=upstream-session; path=/");
            context.Response.StatusCode = context.Request.Path == "/notify" ? 202 : 200;
            await context.Response.WriteAsync(context.Request.Path == "/notify" ? "queued" : $"rate {Interlocked.Increment(ref answers)}");
        });
        app.StartAsync().GetAwaiter().GetResult();
        return app;
    }

    public TargetRepo(bool withDatabase = false, bool withUpstream = false)
    {
        var toolDll = ToolDll;
        var upstreamUrl = $"http://127.0.0.1:{FreePort()}";
        _upstream = withUpstream ? StartUpstream(upstreamUrl) : null;
        UpstreamUrl = withUpstream ? upstreamUrl : null;
        var standIns = withUpstream ? $$"""  "standIns": [ { "name": "rates", "upstream": "{{upstreamUrl}}" } ],""" : "";
        var environment = withUpstream ? """, "environment": { "FIXTURE_UPSTREAM": "{standIn:rates}" }""" : "";
        _databaseFile = withDatabase ? Path + "-fixture.db" : null;
        var database = withDatabase
            ? $$"""
              "databases": [ { "name": "shop", "provider": "sqlite", "connectionStringVariable": "FIXTURE_DB" } ],
              "resetDatabase": { "command": "dotnet", "args": ["{{toolDll}}", "fixture-reset", "{{_databaseFile.Replace("\\", "/")}}"] },
            """
            : "";
        Write(".netanything/config.json", $$"""
            {
              "start": { "command": "dotnet", "args": ["{{toolDll}}", "fixture", "{baseUrl}"]{{environment}} },
              {{database}}
              {{standIns}}
              "baseUrl": "{{BaseUrl}}",
              "readyTimeoutSeconds": 30
            }
            """);
        Write(".netanything/requests.json", """
            [
              { "id": "home", "method": "GET", "path": "/" },
              { "id": "items", "method": "GET", "path": "/items" },
              { "id": "add-item", "method": "POST", "path": "/items", "antiforgeryFrom": "home", "form": { "name": "Mug" } },
              { "id": "add-item-no-token", "method": "POST", "path": "/items", "form": { "name": "Mug" } },
              { "id": "order", "method": "GET", "path": "/orders/1" },
              { "id": "order-missing", "method": "GET", "path": "/orders/9" },
              { "id": "me", "method": "GET", "path": "/me" },
              { "id": "boom", "method": "GET", "path": "/boom" }
            ]
            """);
        if (withDatabase)
        {
            Write(".netanything/requests.json", Read(".netanything/requests.json").Replace("{ \"id\": \"boom\"", "{ \"id\": \"place-order\", \"method\": \"POST\", \"path\": \"/orders\" },\n  { \"id\": \"read-order\", \"method\": \"GET\", \"path\": \"/orders/1\" },\n  { \"id\": \"boom\""));
        }

        if (withUpstream)
        {
            Write(".netanything/requests.json", Read(".netanything/requests.json").Replace("{ \"id\": \"boom\"", "{ \"id\": \"rates\", \"method\": \"GET\", \"path\": \"/rates\" },\n  { \"id\": \"notify\", \"method\": \"POST\", \"path\": \"/notify\" },\n  { \"id\": \"boom\""));
        }

        Write("app.txt", "original");
        Git("init", "-q", "-b", "main");
        Commit("original app");
    }

    /// <summary>Runs a tool command in this repo, with the fixture app behaving as <paramref name="variant"/>.</summary>
    public async Task<(int ExitCode, string Output)> Run(string variant, params string[] args)
    {
        var output = new StringWriter();
        var environment = new Dictionary<string, string> { ["NETANYTHING_FIXTURE_VARIANT"] = variant };
        if (_databaseFile is not null)
        {
            environment["FIXTURE_DB"] = $"Data Source={_databaseFile}";
        }

        var exitCode = await Cli.RunAsync(args, output, Path, environment);
        return (exitCode, output.ToString());
    }

    public async Task RecordAndCommit()
    {
        var (exitCode, output) = await Run("", "record");
        Assert.True(exitCode == 0, output);
        Commit("record behaviour");
    }

    public void Write(string relativePath, string content)
    {
        var path = System.IO.Path.Combine(Path, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public string Read(string relativePath) => File.ReadAllText(System.IO.Path.Combine(Path, relativePath));

    public void Commit(string message)
    {
        Git("add", "-A");
        Git("-c", "user.name=test", "-c", "user.email=test@localhost", "commit", "-q", "-m", message);
    }

    public string GitOutput(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Path, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed");
        return output;
    }

    public void Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Path, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
    }

    public void Dispose()
    {
        _upstream?.StopAsync().GetAwaiter().GetResult();
        try
        {
            foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(Path, recursive: true);
            if (_databaseFile is not null)
            {
                File.Delete(_databaseFile);
            }
        }
        catch (IOException)
        {
            // A leftover temp folder must not fail a test.
        }
    }

    private static readonly HashSet<int> HandedOut = [];

    // Tests run in parallel and a chosen port stays unused until the app starts. A port from the operating system's
    // ephemeral range (port 0) can be handed straight to another listener in that time, on Linux in particular, so
    // ports come from below both Linux's (32768-) and Windows' (49152-) ephemeral ranges, each one only once.
    private static int FreePort()
    {
        lock (HandedOut)
        {
            while (true)
            {
                var port = Random.Shared.Next(20000, 30000);
                if (!HandedOut.Add(port))
                {
                    continue;
                }

                try
                {
                    using var listener = new TcpListener(IPAddress.Loopback, port);
                    listener.Start();
                    return port;
                }
                catch (SocketException)
                {
                    // Taken by something else on this machine; try another.
                }
            }
        }
    }
}
