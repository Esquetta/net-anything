using System.Diagnostics;

namespace NetAnything.Fixture;

/// <summary>
/// A small console program, the console counterpart of <see cref="FixtureApp"/>: output with run-to-run noise, files
/// it writes, standard input, exit codes and an unhandled exception. <c>NETANYTHING_FIXTURE_VARIANT</c> plants the
/// wrong behaviours the gate must catch. It runs outside the tool's own error handling, as a real program would.
/// </summary>
public static class FixtureCli
{
    // A junction on Windows (no special rights needed), a symbolic link elsewhere.
    private static void Link(string path, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            using var mklink = Process.Start(new ProcessStartInfo("cmd", ["/c", "mklink", "/J", path, target]) { RedirectStandardOutput = true, UseShellExecute = false })!;
            mklink.WaitForExit();
            if (mklink.ExitCode != 0)
            {
                throw new InvalidOperationException($"mklink /J {path} failed with exit code {mklink.ExitCode}");
            }
        }
        else
        {
            Directory.CreateSymbolicLink(path, target);
        }
    }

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

            case ["edit-seed"]:
                // Changes and removes files that were there before the run.
                File.AppendAllText(Path.Combine("out", "seed.txt"), "edited\n");
                File.Delete(Path.Combine("out", "old.txt"));
                File.WriteAllBytes(Path.Combine("out", "blob.bin"), [0, 1, 2, variant == "cli-binary" ? (byte)4 : (byte)3]);
                return 0;

            case ["link", var target]:
                // A program that links something in its output folder elsewhere; the tool must never follow it.
                Directory.CreateDirectory("out");
                Link(Path.Combine("out", "link"), target);
                return 0;

            case ["swap-out", var target]:
                // A program that replaces its whole output folder with a link elsewhere.
                Directory.Delete("out", recursive: true);
                Link("out", target);
                return 0;

            case ["validate"]:
                // An error the program reports itself, with its own exit code: not a crash.
                Console.Error.WriteLine("ValidationError: name required");
                Console.Error.WriteLine("see --help");
                return variant == "cli-validate" ? 1 : 2;

            case ["expires"]:
                Console.WriteLine($"took {Random.Shared.Next(1, 50)} ms");
                Console.WriteLine(variant == "cli-expiry" ? "the token expires in 3600 s" : "the token expires in 30 s");
                return 0;

            case ["timeout"]:
                Console.WriteLine($"configured timeout {TimeSpan.FromMinutes(30)}");
                return 0;

            case ["log"]:
                // What an app with a logger leaves behind: a line that starts with the time, a duration in parentheses
                // and a duration under a JSON key.
                Directory.CreateDirectory("out");
                var took = Random.Shared.Next(1000, 1000000);
                File.WriteAllLines(Path.Combine("out", "app.log"),
                [
                    $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [INF] Started",
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [INF] {(variant == "cli-log" ? "Finished" : "Completed")} ({took} ms)",
                    $$"""{"event":"done","durationMilliseconds":{{took}},"timeoutMilliseconds":{{(variant == "cli-log-timeout" ? 500 : 30000)}}}""",
                ]);
                return 0;

            case ["daily"]:
                // Values that follow the clock too slowly for two runs to differ: the day in a file name and in a line.
                Directory.CreateDirectory("out");
                File.WriteAllText(Path.Combine("out", $"report-{DateTime.Today:yyyyMMdd}.txt"), "3 orders\n");
                Console.WriteLine($"Report of {DateTime.Today:yyyy-MM-dd}, since 2019-03-14");
                return 0;

            case ["env", var name]:
                Console.WriteLine(Environment.GetEnvironmentVariable(name));
                return 0;

            case ["crash-after-output"]:
                Console.Error.WriteLine(variant == "cli-warning" ? "warning: disk almost full" : "warning: cache is cold");
                throw new InvalidOperationException($"crashed at {DateTime.Now:O}");

            case ["drop", var name]:
                // A trigger for the worker fixture: a file in the folder it watches.
                Directory.CreateDirectory("inbox");
                File.WriteAllText(Path.Combine("inbox", name + ".txt"), name);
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
