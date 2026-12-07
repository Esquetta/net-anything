using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NetAnything.Fixture;

/// <summary>
/// A small worker service, the worker counterpart of <see cref="FixtureApp"/>: it picks up files dropped into
/// <c>inbox/</c>, stores each in SQLite, tells another service, writes a receipt to <c>outbox/</c>, and writes a last
/// file while stopping. <c>NETANYTHING_FIXTURE_VARIANT</c> plants the wrong behaviours the gate must catch.
/// </summary>
public static class FixtureWorker
{
    public static async Task<int> RunAsync()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddHostedService<InboxWorker>();
        builder.Services.AddHttpClient();
        await builder.Build().RunAsync();
        return 0;
    }

    private sealed class InboxWorker(ILogger<InboxWorker> logger, IHttpClientFactory clients) : BackgroundService
    {
        private readonly string _variant = Environment.GetEnvironmentVariable(FixtureApp.VariantVariable) ?? "";
        private readonly string? _database = Environment.GetEnvironmentVariable(FixtureApp.DatabaseVariable);
        private readonly string? _upstream = Environment.GetEnvironmentVariable(FixtureApp.UpstreamVariable);
        // With FIXTURE_JOURNAL set it keeps a log open for writing the way a logging library does: others may read it.
        private readonly bool _keepsJournal = Environment.GetEnvironmentVariable("FIXTURE_JOURNAL") is not null;
        private StreamWriter? _journal;

        protected override async Task ExecuteAsync(CancellationToken stopping)
        {
            FixtureApp.Execute(_database, "CREATE TABLE IF NOT EXISTS Items (Id INTEGER PRIMARY KEY, Name TEXT, Price REAL)");
            Directory.CreateDirectory("inbox");
            while (!stopping.IsCancellationRequested)
            {
                foreach (var file in Directory.GetFiles("inbox", "*.txt").Order(StringComparer.Ordinal))
                {
                    await ProcessAsync(file);
                }

                try
                {
                    await Task.Delay(100, stopping);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task ProcessAsync(string file)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (_variant == "worker-slow")
            {
                await Task.Delay(TimeSpan.FromSeconds(30));
            }

            FixtureApp.Execute(_database, "INSERT INTO Items (Name, Price) VALUES ($name, $price)", ("$name", name), ("$price", _variant == "worker-db" ? 2.0 : 1.0));
            if (_upstream is not null)
            {
                using var content = new StringContent($"{{\"item\":\"{name}\"}}", System.Text.Encoding.UTF8, "application/json");
                await clients.CreateClient().PostAsync($"{_upstream}/notify", content);
            }

            Directory.CreateDirectory("outbox");
            File.WriteAllText(Path.Combine("outbox", name + ".done"), _variant == "worker-file" ? $"handled {name}\n" : $"processed {name}\n");
            if (_keepsJournal)
            {
                _journal ??= new StreamWriter(new FileStream(Path.Combine("outbox", "journal.log"), FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true, NewLine = "\n" };
                _journal.WriteLine($"journal {name}");
            }

            File.Delete(file);
            if (name == "bad")
            {
                logger.LogWarning(_variant == "worker-log" ? "Item {Name} looks odd" : "Item {Name} has no price", name);
            }

            logger.LogInformation("Processed {Name} at {Time}", name, DateTimeOffset.Now);
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken);
            _journal?.Dispose();
            Directory.CreateDirectory("outbox");
            File.WriteAllText(Path.Combine("outbox", "shutdown.txt"), _variant == "worker-stop" ? "stopped\n" : "stopped cleanly\n");
        }
    }
}
