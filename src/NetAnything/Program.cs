using System.Runtime.InteropServices;
using NetAnything;

// The console fixture must crash like a real program, so it runs before the tool's own error handling.
if (args is ["fixture-cli", .. var fixtureArgs])
{
    return NetAnything.Fixture.FixtureCli.Run(fixtureArgs);
}

// The worker fixture runs a Generic Host of its own, with its own Ctrl+C handling.
if (args is ["fixture-worker"])
{
    return await NetAnything.Fixture.FixtureWorker.RunAsync();
}

// Asks a worker to stop as Ctrl+C would. On Windows that means attaching to its console, which this process does so
// that the tool itself never leaves its own.
if (args is ["stop-gently", var pid])
{
    return WorkerSignal.SendStop(int.Parse(pid, System.Globalization.CultureInfo.InvariantCulture));
}

// Ctrl+C, a closed window or SIGTERM end the tool without running its cleanup. The app it started must not be left
// holding the port, and folders a console program changed must be put back: their originals are only in memory.
Console.CancelKeyPress += (_, _) => AppRun.KillRunningApp();
using var terminated = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => AppRun.KillRunningApp());

return await Cli.RunAsync(args, Console.Out, Directory.GetCurrentDirectory());
