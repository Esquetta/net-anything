namespace NetAnything;

/// <summary>
/// Tells what the steps never reach: routes of an http app, read from its source, or public members of a library,
/// asked of the call host. It only informs: a route without a step is behaviour no gate compares.
/// </summary>
public static class Coverage
{
    public static async Task<int> RunAsync(Workspace workspace, TextWriter output, IReadOnlyDictionary<string, string>? appEnvironment, string? folder)
    {
        var config = workspace.Config;
        if (config.IsLibrary)
        {
            return folder is null
                ? await LibraryAsync(workspace, output, appEnvironment)
                : throw new ToolException("--in limits the source that is read for routes; a library's members come from its assembly.");
        }

        return config.Kind == Config.Http
            ? Http(workspace, output, folder)
            : throw new ToolException($"coverage lists the routes of an http app and the public members of a library. For a {config.Kind} app, 'net-anything probe' tells how much the recording checks.");
    }

    private static int Http(Workspace workspace, TextWriter output, string? folder)
    {
        var steps = workspace.Requests;
        var (routes, unreadable) = Routes.Find(workspace.RepoDirectory, folder);
        if (routes.Count == 0)
        {
            output.WriteLine($"FAIL: no route was found in the C# source{(folder is null ? "" : $" under {folder}")}.");
            output.WriteLine("coverage reads Map* calls with a literal pattern, controller actions and Razor pages from files tracked by git. Check --in, or use 'net-anything probe' for an app whose routes are added in another way.");
            return 1;
        }

        var touched = routes.Where(route => steps.Any(step => route.Serves(step.Method!, step.Path!))).ToList();
        output.WriteLine($"{touched.Count} of {routes.Count} routes found in the source are reached by a step.");
        var untouched = routes.Except(touched).ToList();
        if (untouched.Count > 0)
        {
            output.WriteLine("No step reaches:");
            var width = untouched.Max(route => route.Display.Length);
            foreach (var route in untouched)
            {
                output.WriteLine($"  {route.Display.PadRight(width)}  {route.Where}");
            }
        }

        var elsewhere = steps.Where(step => !routes.Any(route => route.Serves(step.Method!, step.Path!))).ToList();
        if (elsewhere.Count > 0)
        {
            output.WriteLine("Steps that reach none of these routes (a static file, middleware, or a route the source does not show):");
            foreach (var step in elsewhere)
            {
                output.WriteLine($"  {step.Id}: {step.Method} {step.Path}");
            }
        }

        if (unreadable.Count > 0)
        {
            output.WriteLine($"note: {unreadable.Count} more {(unreadable.Count == 1 ? "route is" : "routes are")} not counted, because the source does not say where {(unreadable.Count == 1 ? "it is" : "they are")} served (a pattern that is not a literal, or a pattern without a name on a builder handed in from elsewhere): {string.Join(", ", unreadable)}");
        }

        if (routes.Any(route => route.Conventional))
        {
            output.WriteLine("note: an action without a route attribute is taken to be served by {controller=Home}/{action=Index}/{id?}.");
        }

        if (routes.Any(route => route.AnyPrefix))
        {
            output.WriteLine("note: ... marks a route added to a builder that is handed in from elsewhere; what comes before its pattern is not known, so any path that ends like it counts.");
        }

        if (touched.Count > 0)
        {
            output.WriteLine("note: a step counts for every route its path fits, so two routes with the same path are both reached by one step.");
        }

        output.WriteLine("The routes come from reading the source, not from running the app: a route that a library or a loop adds is not listed, and a step that reaches a route may still check little of it ('net-anything probe' measures that).");
        return 0;
    }

    private static async Task<int> LibraryAsync(Workspace workspace, TextWriter output, IReadOnlyDictionary<string, string>? appEnvironment)
    {
        var members = (await AppRun.DescribeLibraryAsync(workspace, appEnvironment, codeOnly: true))
            .Where(line => line.Length > 0).Select(line => line.Split('\t', 2)).Select(parts => (Type: parts[0], Line: parts[^1])).ToList();
        // The calls are made once, as a gate makes them: only the call host knows which overload a step reaches.
        var answers = workspace.Outgoing;
        if (workspace.Config.StandIns is { Length: > 0 } && !workspace.Exists("outgoing.json"))
        {
            throw new ToolException($"The library calls other services, and there is no {Workspace.FolderName}/outgoing.json with their answers yet. Record first: coverage does not ask the real services.");
        }

        var responses = (await AppRun.ReplayAsync(workspace, appEnvironment, answers)).Responses;
        var called = responses.Select(response => response.Member).OfType<string>().ToHashSet(StringComparer.Ordinal);

        output.WriteLine($"{members.Count(member => called.Contains(member.Line))} of {members.Count} public members of the library are called by a step.");
        var types = members.GroupBy(member => member.Type).ToList();
        var partly = types.Where(type => type.Any(member => called.Contains(member.Line)) && !type.All(member => called.Contains(member.Line))).ToList();
        if (partly.Count > 0)
        {
            output.WriteLine("No step calls these members of a type that is called:");
            foreach (var member in partly.SelectMany(type => type).Where(member => !called.Contains(member.Line)))
            {
                output.WriteLine("  " + member.Line);
            }
        }

        var never = types.Where(type => !type.Any(member => called.Contains(member.Line))).ToList();
        if (never.Count > 0)
        {
            output.WriteLine("No step calls anything of these types ('net-anything calls' lists their members):");
            foreach (var type in never)
            {
                output.WriteLine($"  {type.Key} ({type.Count()} {(type.Count() == 1 ? "member" : "members")})");
            }
        }

        foreach (var response in responses.Where(response => response.Call && response.Member is null))
        {
            output.WriteLine($"note: step {response.StepId} called nothing: {response.Error}");
        }

        output.WriteLine("Counted: constructors, methods and static properties that hold code of the library. Left out: abstract and generic methods, delegates, constructors and static members of generic types, what the compiler writes (a record's Equals, an automatic property), and instance properties, which are read whenever their object is a result.");
        return 0;
    }
}
