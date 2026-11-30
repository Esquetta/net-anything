using NetAnything;

// Ctrl+C ends the tool without running its cleanup; the app it started must not be left holding the port.
Console.CancelKeyPress += (_, _) => AppRun.KillRunningApp();

return await Cli.RunAsync(args, Console.Out, Directory.GetCurrentDirectory());
