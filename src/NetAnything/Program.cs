using NetAnything;

// The console fixture must crash like a real program, so it runs before the tool's own error handling.
if (args is ["fixture-cli", .. var fixtureArgs])
{
    return NetAnything.Fixture.FixtureCli.Run(fixtureArgs);
}

// Ctrl+C ends the tool without running its cleanup; the app it started must not be left holding the port.
Console.CancelKeyPress += (_, _) => AppRun.KillRunningApp();

return await Cli.RunAsync(args, Console.Out, Directory.GetCurrentDirectory());
