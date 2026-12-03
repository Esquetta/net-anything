using System.Diagnostics;

namespace NetAnything.Fixture;

/// <summary>
/// A small console program, the console counterpart of <see cref="FixtureApp"/>: output with run-to-run noise, files
/// it writes, standard input, exit codes and an unhandled exception. <c>NETANYTHING_FIXTURE_VARIANT</c> plants the
/// wrong behaviours the gate must catch. It runs outside the tool's own error handling, as a real program would.
/// </summary>
public static class FixtureCli
{
    public static int Run(string[] args)
    {
        var variant = Environment.GetEnvironmentVariable(FixtureApp.VariantVariable) ?? "";
        switch (args)
        {
            case ["greet", var name]:
                Console.WriteLine(variant == "cli-output" ? $"Hi, {name}!" : $"Hello, {name}!");
                return 0;

            case ["add-item", var name]:
                Directory.CreateDirectory(Path.Combine("out", "items"));
                File.WriteAllText(Path.Combine("out", "items", name + ".txt"),
                    $"name={(variant == "cli-file" ? name.ToUpperInvariant() : name)}\nid={Guid.NewGuid()}\n");
                Console.WriteLine($"Added {name}");
                return 0;

            case ["list"]:
                var folder = Path.Combine("out", "items");
                foreach (var file in (Directory.Exists(folder) ? Directory.GetFiles(folder) : []).Order(StringComparer.Ordinal))
                {
                    Console.WriteLine(Path.GetFileNameWithoutExtension(file));
                }

                return 0;

            case ["upper"]:
                Console.Write(Console.In.ReadToEnd().ToUpperInvariant());
                return 0;

            case ["check", var number]:
                if (int.Parse(number, System.Globalization.CultureInfo.InvariantCulture) > (variant == "cli-exit" ? 5 : 10))
                {
                    Console.Error.WriteLine("too big");
                    return 3;
                }

                Console.WriteLine("ok");
                return 0;

            case ["work"]:
                // Noise every console tool has: a scratch folder and a measured duration.
                var watch = Stopwatch.StartNew();
                Console.WriteLine($"Working in {Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())}");
                Thread.Sleep(Random.Shared.Next(5, 40));
                Console.WriteLine($"Done at {DateTimeOffset.Now:yyyy-MM-ddTHH:mm:ss.fffzzz}, took {watch.ElapsedMilliseconds} ms");
                return 0;

            case ["token"]:
                Console.WriteLine($"token: {Guid.NewGuid()}");
                return 0;

            case ["use", var token]:
                Console.WriteLine($"used a token of {token.Length} characters");
                return 0;

            case ["slow"]:
                if (variant == "cli-slow")
                {
                    Thread.Sleep(TimeSpan.FromSeconds(30));
                }

                Console.WriteLine("done");
                return 0;

            case ["crash"]:
                // The message changes on every run; only the type is behaviour.
                throw variant == "cli-exception"
                    ? new ArgumentException($"crashed at {DateTime.Now:O}")
                    : new InvalidOperationException($"crashed at {DateTime.Now:O}");

            default:
                Console.Error.WriteLine("usage: fixture-cli greet <name> | add-item <name> | list | upper | check <n> | work | token | use <token> | slow | crash");
                return 2;
        }
    }
}
