using System.Runtime.InteropServices;
using NetAnything;

// The console fixture must crash like a real program, so it runs before the tool's own error handling.
if (args is ["fixture-cli", .. var fixtureArgs])
{
    return NetAnything.Fixture.FixtureCli.Run(fixtureArgs);
}

// Ctrl+C, a closed window or SIGTERM end the tool without running its cleanup. The app it started must not be left
// holding the port, and folders a console program changed must be put back: their originals are only in memory.
Console.CancelKeyPress += (_, _) => AppRun.KillRunningApp();
using var terminated = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => AppRun.KillRunningApp());

return await Cli.RunAsync(args, Console.Out, Directory.GetCurrentDirectory());
