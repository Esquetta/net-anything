using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using NetAnything.CallHost;

// net-anything-callhost <library.dll>         answers one call per line of standard input with one line of output
// net-anything-callhost --list <library.dll>  prints the library's public API
// net-anything-callhost --list-code <library.dll>  prints the part of it that coverage counts, as <type><tab><line>
if (args.Length is < 1 or > 2 || (args.Length == 2 && args[0] is not ("--list" or "--list-code")))
{
    Console.Error.WriteLine("usage: net-anything-callhost [--list | --list-code] <library.dll>");
    return 2;
}

// The protocol owns standard output; whatever the library prints is captured per call instead.
var protocol = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
var library = Library.Load(Path.GetFullPath(args[^1]));
if (args.Length == 2)
{
    // For coverage each line names its type first, so that the members can be told by type.
    foreach (var (type, line) in Api.Describe(library, codeOnly: args[0] == "--list-code"))
    {
        protocol.WriteLine(args[0] == "--list-code" ? $"{type}\t{line}" : line);
    }

    return 0;
}

var printed = new StringWriter();
var printedErrors = new StringWriter();
Console.SetOut(printed);
Console.SetError(printedErrors);
// The protocol owns standard input too: a library that reads the console reads nothing, not the next call.
using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
Console.SetIn(TextReader.Null);

// Every protocol line starts with a mark the tool chose; any other line on standard output was written by the library
// past Console.Out, and the tool keeps it as that call's output.
var mark = Environment.GetEnvironmentVariable("NETANYTHING_CALLHOST_MARK") ?? "";
protocol.WriteLine(mark + JsonSerializer.Serialize(new Ready(RuntimeInformation.FrameworkDescription)));

var calls = new Calls(library, printed, printedErrors);
while (input.ReadLine() is { } line)
{
    var step = JsonSerializer.Deserialize<CallStep>(line, Calls.ProtocolJson)!;
    protocol.WriteLine(mark + JsonSerializer.Serialize(calls.Run(step), Calls.ProtocolJson));
}

return 0;

internal sealed record Ready(string Runtime);
