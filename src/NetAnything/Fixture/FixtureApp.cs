using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace NetAnything.Fixture;

/// <summary>
/// A small web app with the kinds of run-to-run noise real apps have (tokens, GUIDs, clocks),
/// plus named wrong variants. selftest and the tool's own tests record and gate it.
/// </summary>
public static class FixtureApp
{
    public const string VariantVariable = "NETANYTHING_FIXTURE_VARIANT";

    /// <summary>Variants that change behaviour; the gate must refuse each of them.</summary>
    /// <summary>Name of the variable with the fixture's SQLite connection string. Without it the fixture stores nothing.</summary>
    public const string DatabaseVariable = "FIXTURE_DB";

    /// <summary>Name of the variable with the path prefixes this instance answers with 404, separated by commas.</summary>
    public const string NotPortedVariable = "NETANYTHING_FIXTURE_NOT_PORTED";

    /// <summary>Name of the variable with the address of the service the fixture calls.</summary>
    public const string UpstreamVariable = "FIXTURE_UPSTREAM";

    public static async Task<int> RunAsync(string url)
    {
        var variant = Environment.GetEnvironmentVariable(VariantVariable) ?? "";
        if (variant == "noisy-crash")
        {
            // An early error followed by so much routine output that the error is far from the end.
            Console.WriteLine("fail: Fixture[0]");
            Console.WriteLine("      seeding failed: the model has pending changes");
            for (var request = 0; request < 200; request++)
            {
                Console.WriteLine($"info: request {request} handled");
            }

            return 1;
        }

        if (variant == "crash")
        {
            Console.Error.WriteLine("fixture: the crash variant refuses to start");
            return 1;
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(url);
        var app = builder.Build();
        app.UseDeveloperExceptionPage();

        // Routes an unfinished port does not serve yet: the fixture answers them with 404, as that port would.
        var notPorted = (Environment.GetEnvironmentVariable(NotPortedVariable) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
        // Routes a port serves but got wrong: they answer, with a failure.
        var broken = (Environment.GetEnvironmentVariable("NETANYTHING_FIXTURE_BROKEN") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
        app.Use(async (context, next) =>
        {
            if (broken.Any(prefix => context.Request.Path.StartsWithSegments(prefix)))
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            }

            if (notPorted.Any(prefix => context.Request.Path.StartsWithSegments(prefix)))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next();
        });

        var issuedTokens = new ConcurrentDictionary<string, bool>();
        var database = Environment.GetEnvironmentVariable(DatabaseVariable);
        Execute(database, "CREATE TABLE IF NOT EXISTS Items (Id INTEGER PRIMARY KEY, Name TEXT, Price REAL)");
        Execute(database, "CREATE TABLE IF NOT EXISTS Orders (Id TEXT PRIMARY KEY, PlacedAt TEXT, Total REAL)");
        // The "seed" variant starts with other data and answers every request as before.
        Execute(database, $"INSERT INTO Items (Name, Price) VALUES ('Mug', {(variant == "seed" ? "7.5" : "8.5")})");

        app.MapGet("/", (HttpContext context) =>
        {
            var token = NewToken();
            issuedTokens[token] = true;
            var cookie = $".AspNetCore.Antiforgery.fixture=CfDJ8{NewToken()}; path=/; samesite=strict"
                + (variant == "cookie" ? "" : "; httponly");
            context.Response.Headers.Append("Set-Cookie", cookie);
            return Results.Content(
                $"""
                <h1>Fixture shop</h1>
                <form method="post" action="/items">
                <input name="name" />
                <input name="__RequestVerificationToken" type="hidden" value="{token}" /></form>
                """, "text/html");
        });

        app.MapGet("/items", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = variant == "header" ? "public, max-age=60" : "no-store";
            var price = variant == "body" ? 9.50m : 8.50m;
            var noise = variant == "flaky" ? $",\"visits\":{RandomNumberGenerator.GetInt32(1_000_000)}" : "";
            return Results.Content($$"""[{"id":1,"name":"Mug","price":{{price:F2}}{{noise}}}]""", "application/json");
        });

        app.MapPost("/items", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync();
            if (!issuedTokens.ContainsKey(form["__RequestVerificationToken"].ToString()))
            {
                return Results.BadRequest();
            }

            // The "database" variant answers as before but stores a different price.
            Execute(database, "INSERT INTO Items (Name, Price) VALUES ($name, $price)", ("$name", form["name"].ToString()), ("$price", variant == "database" ? 0 : 8.5));
            return Results.Redirect("/items");
        });

        app.MapGet("/orders/{id:int}", (int id) => id == 1
            ? Results.Content(
                $"<p>Order {Guid.NewGuid()}</p><p>Placed {DateTimeOffset.Now.ToString("M/d/yyyy h:mm:ss tt zzz", CultureInfo.InvariantCulture)}</p><p>Total 34.00</p>",
                "text/html")
            : Results.Text("No such order.", statusCode: variant == "status" ? 404 : 400));

        app.MapPost("/orders", () =>
        {
            Execute(database, "INSERT INTO Orders (Id, PlacedAt, Total) VALUES ($id, $placedAt, 34)",
                ("$id", Guid.NewGuid().ToString()), ("$placedAt", DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture)));
            return Results.Text("created", statusCode: 201);
        });

        // Calls to another service, whose address comes from configuration.
        var upstream = Environment.GetEnvironmentVariable(UpstreamVariable);
        var client = new HttpClient();
        app.MapGet("/rates", async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{upstream}/rate?currency={(variant == "outgoing-extra" ? "USD" : "EUR")}");
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer secret-token");
            if (variant != "outgoing-header")
            {
                request.Headers.TryAddWithoutValidation("X-Api-Key", "fixture-key");
            }

            using var response = await client.SendAsync(request);
            return Results.Text(response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync() : $"rates unavailable ({(int)response.StatusCode})");
        });

        // A call whose address is different on every run; it can be recorded but never answered again.
        app.MapGet("/quote", async () => Results.Text((await client.GetAsync($"{upstream}/rate?nonce={Guid.NewGuid()}")).StatusCode.ToString()));

        // The "outgoing" variant answers as before but tells the other service a different amount.
        app.MapPost("/notify", async () =>
        {
            using var content = new StringContent(variant == "outgoing" ? "{\"amount\":35}" : "{\"amount\":34}", System.Text.Encoding.UTF8, "application/json");
            using var response = await client.PostAsync($"{upstream}/notify", content);
            return Results.Text("sent");
        });

        // Says back what it was sent, for requests that carry a body and headers of their own.
        // A footer like many apps render: the name of the machine that served the page. NETANYTHING_FIXTURE_HOST
        // makes it print another name, to show that only the gating machine's own name is scrubbed.
        app.MapGet("/host", () => Results.Text($"Served by {Environment.GetEnvironmentVariable("NETANYTHING_FIXTURE_HOST") ?? Environment.MachineName}."));

        app.MapPost("/echo", async (HttpContext context) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            return Results.Text($"{context.Request.Method} {context.Request.ContentType} {context.Request.Headers["SOAPAction"]} {await reader.ReadToEndAsync()}");
        });

        app.MapGet("/me", () => Results.Content(
            $$"""{"id":"{{Guid.NewGuid()}}","token":"eyJ{{NewToken()}}.eyJ{{NewToken()}}.{{NewToken()}}"}""",
            "application/json"));

        app.MapGet("/boom", string () => variant switch
        {
            "error-type" => throw new ArgumentException($"boom {Guid.NewGuid()}"),
            "error-message" => throw new InvalidOperationException($"a different message {Guid.NewGuid()}"),
            _ => throw new InvalidOperationException($"boom {Guid.NewGuid()}"),
        });

        await app.RunAsync();
        return 0;
    }

    /// <summary>Deletes the fixture's database file so that the next run starts from the seed data.</summary>
    public static int ResetDatabase(string[] args)
    {
        if (!args.Contains("--nothing"))
        {
            File.Delete(args[^1]);
        }

        return 0;
    }

    internal static void Execute(string? connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        if (connectionString is null)
        {
            return;
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder(connectionString) { Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
}
