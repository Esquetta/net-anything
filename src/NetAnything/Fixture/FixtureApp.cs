using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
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
    public static readonly string[] WrongVariants = ["status", "body", "header", "cookie", "error-type", "crash"];

    public static async Task<int> RunAsync(string url)
    {
        var variant = Environment.GetEnvironmentVariable(VariantVariable) ?? "";
        if (variant == "crash")
        {
            return 1;
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(url);
        var app = builder.Build();
        app.UseDeveloperExceptionPage();

        var issuedTokens = new ConcurrentDictionary<string, bool>();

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
            return issuedTokens.ContainsKey(form["__RequestVerificationToken"].ToString())
                ? Results.Redirect("/items")
                : Results.BadRequest();
        });

        app.MapGet("/orders/{id:int}", (int id) => id == 1
            ? Results.Content(
                $"<p>Order {Guid.NewGuid()}</p><p>Placed {DateTimeOffset.Now.ToString("M/d/yyyy h:mm:ss tt zzz", CultureInfo.InvariantCulture)}</p><p>Total 34.00</p>",
                "text/html")
            : Results.Text("No such order.", statusCode: variant == "status" ? 404 : 400));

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

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
}
