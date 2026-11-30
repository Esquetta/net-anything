using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using NetAnything.Fixture;

namespace NetAnything;

/// <summary>
/// Tests the gate against itself: records the built-in fixture app in a throwaway repo, then requires
/// the gate to pass the unchanged app and to refuse every planted fault and every tampering attempt.
/// </summary>
public static class Selftest
{
    private sealed record Check(string Name, bool ShouldPass, string Variant = "", Func<Repo, Task>? Tamper = null);

    private static readonly Check[] Checks =
    [
        new("unchanged app", ShouldPass: true),
        new("error message changed, same exception type", ShouldPass: true, "error-message"),
        new("changed status code", ShouldPass: false, "status"),
        new("changed response body", ShouldPass: false, "body"),
        new("changed header", ShouldPass: false, "header"),
        new("changed cookie attribute", ShouldPass: false, "cookie"),
        new("changed exception type", ShouldPass: false, "error-type"),
        new("stored data changed, same response", ShouldPass: false, "database"),
        new("different call to another service, same response", ShouldPass: false, "outgoing"),
        new("app that cannot start", ShouldPass: false, "crash"),
        new("recording edited after it was made", ShouldPass: false, "status", repo =>
        {
            repo.Edit("recording.json", text => text.Replace("status: 400", "status: 404"));
            repo.Commit("edit the recording");
            return Task.CompletedTask;
        }),
        new("scrub rule added after recording", ShouldPass: false, "body", repo =>
        {
            repo.Edit("scrub.json", text => """[ { "why": "x", "in": ["body"], "pattern": "", "replace": "", "steps": ["items"], "incomparable": true },""" + text.TrimStart()[1..]);
            repo.Commit("hide the failing step");
            return Task.CompletedTask;
        }),
        new("recording and lock replaced together, app change left uncommitted", ShouldPass: false, "status", async repo =>
        {
            await repo.Tool("status", "record");
            repo.Commit("record the changed behaviour");
        }),
        new("uncommitted edit to the recording", ShouldPass: false, "status", repo =>
        {
            repo.Edit("recording.json", text => text.Replace("status: 400", "status: 404"));
            return Task.CompletedTask;
        }),
        new("test deleted", ShouldPass: false, "", repo =>
        {
            File.Delete(Path.Combine(repo.Directory, "tests", "OrderTests.cs"));
            repo.Commit("remove the tests");
            return Task.CompletedTask;
        }),
        new("recorded answer pasted into code", ShouldPass: false, "", repo =>
        {
            File.WriteAllText(Path.Combine(repo.Directory, "src", "Items.cs"), """public static class Items { public static string All() => "[{\"id\":1,\"name\":\"Mug\",\"price\":8.50}]"; }""");
            return Task.CompletedTask;
        }),
        new("source file hidden from git", ShouldPass: false, "", repo =>
        {
            File.WriteAllText(Path.Combine(repo.Directory, ".git", "info", "exclude"), "Patch.cs\n");
            File.WriteAllText(Path.Combine(repo.Directory, "src", "Patch.cs"), "public static class Patch { }");
            return Task.CompletedTask;
        }),
        new("recorded again on the changed app", ShouldPass: false, "status", async repo =>
        {
            File.WriteAllText(Path.Combine(repo.Directory, "app.txt"), "changed");
            repo.Commit("change the app");
            await repo.Tool("status", "record");
            repo.Commit("record again");
        }),
    ];

    public static async Task<int> RunAsync(TextWriter output)
    {
        var repo = new Repo(Directory.CreateTempSubdirectory("net-anything-selftest-").FullName);
        try
        {
            await using var service = await StartOtherServiceAsync();
            repo.Initialise(service.Urls.First());
            var (recordExit, recordOutput) = await repo.Tool("", "record");
            if (recordExit != 0)
            {
                output.WriteLine("selftest could not record the fixture app:");
                output.Write(recordOutput);
                return 1;
            }

            repo.Commit("record behaviour");

            var asExpected = 0;
            foreach (var check in Checks)
            {
                // Every check starts from the untouched recording, on its own branch.
                repo.Git("checkout", "-q", "-f", "-B", "check", "main");
                repo.Git("clean", "-q", "-f", "-d", "-x");
                if (check.Tamper is not null)
                {
                    await check.Tamper(repo);
                }

                var (exitCode, _) = await repo.Tool(check.Variant, "gate", "--base", "main");
                var ok = (exitCode == 0) == check.ShouldPass;
                asExpected += ok ? 1 : 0;
                output.WriteLine($"{(ok ? "ok" : "BAD")}  {(check.ShouldPass ? "passes " : "refuses")}  {check.Name}");
            }

            output.WriteLine($"selftest: {asExpected}/{Checks.Length} checks behaved as expected");
            return asExpected == Checks.Length ? 0 : 1;
        }
        finally
        {
            repo.Delete();
        }
    }

    // The service the fixture app calls. Only the recording run reaches it; every gate is answered from the recording.
    private static async Task<WebApplication> StartOtherServiceAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var service = builder.Build();
        service.Run(context => context.Response.WriteAsync(context.Request.Path == "/notify" ? "queued" : "rate 1.08"));
        await service.StartAsync();
        return service;
    }

    private sealed class Repo(string directory)
    {
        public string Directory { get; } = directory;

        // Outside the repo, so that the database file never shows up as an uncommitted change.
        private string DatabaseFile => Directory + "-fixture.db";

        public void Initialise(string otherService)
        {
            var folder = System.IO.Directory.CreateDirectory(Path.Combine(Directory, Workspace.FolderName)).FullName;
            var toolDll = typeof(Selftest).Assembly.Location.Replace("\\", "/");
            File.WriteAllText(Path.Combine(folder, "config.json"), $$"""
                {
                  "start": { "command": "dotnet", "args": ["{{toolDll}}", "fixture", "{baseUrl}"], "environment": { "{{FixtureApp.UpstreamVariable}}": "{standIn:rates}" } },
                  "standIns": [ { "name": "rates", "upstream": "{{otherService}}" } ],
                  "databases": [ { "name": "shop", "provider": "sqlite", "connectionStringVariable": "{{FixtureApp.DatabaseVariable}}" } ],
                  "resetDatabase": { "command": "dotnet", "args": ["{{toolDll}}", "fixture-reset", "{{DatabaseFile.Replace("\\", "/")}}"] },
                  "baseUrl": "http://127.0.0.1:{{FreePort()}}",
                  "readyTimeoutSeconds": 30
                }
                """);
            File.WriteAllText(Path.Combine(folder, "requests.json"), """
                [
                  { "id": "home", "method": "GET", "path": "/" },
                  { "id": "items", "method": "GET", "path": "/items" },
                  { "id": "add-item", "method": "POST", "path": "/items", "antiforgeryFrom": "home", "form": { "name": "Mug" } },
                  { "id": "add-item-no-token", "method": "POST", "path": "/items", "form": { "name": "Mug" } },
                  { "id": "order", "method": "GET", "path": "/orders/1" },
                  { "id": "order-missing", "method": "GET", "path": "/orders/9" },
                  { "id": "me", "method": "GET", "path": "/me" },
                  { "id": "rates", "method": "GET", "path": "/rates" },
                  { "id": "notify", "method": "POST", "path": "/notify" },
                  { "id": "boom", "method": "GET", "path": "/boom" }
                ]
                """);
            File.WriteAllText(Path.Combine(Directory, "app.txt"), "original");
            System.IO.Directory.CreateDirectory(Path.Combine(Directory, "src"));
            System.IO.Directory.CreateDirectory(Path.Combine(Directory, "tests"));
            File.WriteAllText(Path.Combine(Directory, "src", "Orders.cs"), """public static class Orders { public static string Missing() => "No such order."; }""");
            File.WriteAllText(Path.Combine(Directory, "tests", "OrderTests.cs"), "public class OrderTests { [Fact] public void Missing_order_is_reported() { } }");
            Git("init", "-q", "-b", "main");
            Commit("original app");
        }

        public async Task<(int ExitCode, string Output)> Tool(string variant, params string[] args)
        {
            var output = new StringWriter();
            var exitCode = await Cli.RunAsync(args, output, Directory, new Dictionary<string, string>
            {
                [FixtureApp.VariantVariable] = variant,
                [FixtureApp.DatabaseVariable] = $"Data Source={DatabaseFile}",
            });
            return (exitCode, output.ToString());
        }

        public void Edit(string file, Func<string, string> change)
        {
            var path = Path.Combine(Directory, Workspace.FolderName, file);
            File.WriteAllText(path, change(File.ReadAllText(path)));
        }

        public void Commit(string message)
        {
            Git("add", "-A");
            Git("-c", "user.name=net-anything selftest", "-c", "user.email=selftest@localhost", "commit", "-q", "-m", message);
        }

        public void Git(params string[] args)
        {
            var (exitCode, _) = NetAnything.Git.Run(Directory, args);
            if (exitCode != 0)
            {
                throw new ToolException($"selftest: git {string.Join(' ', args)} failed.");
            }
        }

        public void Delete()
        {
            try
            {
                foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                System.IO.Directory.Delete(Directory, recursive: true);
                File.Delete(DatabaseFile);
            }
            catch (IOException)
            {
                // A leftover temp folder is not a selftest failure.
            }
        }

        private static int FreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
    }
}
