using System.Text;
using System.Text.Json;
using NetAnything.UiHost;

// net-anything-uihost launch <command> [args]: starts the app without taking the front (see Launcher).
if (args is ["launch", _, ..])
{
    return Launcher.Run(args[1..]);
}

// net-anything-uihost: answers one JSON request per line of standard input with one marked line of output.
var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };
var mark = Environment.GetEnvironmentVariable("NETANYTHING_UIHOST_MARK") ?? "";
var protocol = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
using var driver = new Driver();
protocol.WriteLine(mark + JsonSerializer.Serialize(new Reply(true), json));
while (input.ReadLine() is { } line)
{
    var request = JsonSerializer.Deserialize<Request>(line, json)!;
    // An action that hangs (an app that never answers UI Automation) is reported, not waited on forever.
    Driver.Stage = "";
    Driver.Doing = "";
    var handling = Task.Run(() => driver.Handle(request));
    var reply = handling.Wait(TimeSpan.FromSeconds(request.TimeoutSeconds + 5))
        ? handling.Result
        : new Reply(false, Error: $"the action did not finish within {request.TimeoutSeconds + 5} seconds{(Driver.Stage.Length > 0 ? $" (it was {Driver.Stage}{(Driver.Doing.Length > 0 ? $": {Driver.Doing}" : "")})" : "")}");
    protocol.WriteLine(mark + JsonSerializer.Serialize(reply, json));
}

return 0;
