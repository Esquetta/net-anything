using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace NetAnything;

/// <summary>
/// Reads the code change between the recorded commit and the working tree and refuses the cheap ways
/// to make a gate pass without preserving behaviour: removing tests, and pasting recorded answers into code.
/// These checks raise the cost of cheating; they cannot prove its absence (see docs/STATUS.md).
/// </summary>
public static partial class SourceChecks
{
    /// <summary>Shorter literals are too common in ordinary code to be evidence of a pasted answer.</summary>
    public const int MinimumLiteralLength = 12;

    /// <summary>From this length on, even something shaped like a name is too much of a recorded line to be a coincidence.</summary>
    public const int LongPieceLength = 40;

    /// <summary>
    /// True when a new literal carries recorded content: it holds a whole stable piece of a recorded line, or it
    /// is a part of one that is not just a name. Names (of attributes, fields, cookies, CSS properties) occur in
    /// pages too, and code that sets them has to spell them out; a value the app computed (a total, a product name,
    /// a status message) is nothing an honest change needs as a literal.
    /// </summary>
    public static bool IsPastedAnswer(string literal, string recordedPiece) =>
        literal.Contains(recordedPiece, StringComparison.Ordinal)
        || (recordedPiece.Contains(literal, StringComparison.Ordinal) && (literal.Length >= LongPieceLength || !NameShaped().IsMatch(literal)));

    private const string AllCSharpFiles = ":(icase)*.cs";

    private static readonly string[] TestAttributes = ["Fact", "Theory", "Test", "TestMethod", "DataTestMethod", "TestCase", "TestCaseSource"];
    private static readonly string[] TestCaseAttributes = ["InlineData", "TestCase", "DataRow"];
    private static readonly string[] DisablingAttributes = ["Ignore", "Explicit"];
    private static readonly string[] DisablingArguments = ["Skip", "Ignore", "IgnoreReason", "Explicit"];

    /// <summary>
    /// Source that the build would use but that git does not show, so no other check covers it. Whether an ignored
    /// file is compiled is asked of the projects; when they cannot say, it counts as compiled.
    /// </summary>
    /// <param name="baseCommit">The recorded commit, for a gate: a change to what the projects compile is then told apart.</param>
    public static IReadOnlyList<string> HiddenSources(string repo, string? baseCommit = null)
    {
        var ignored = Paths(repo, "ls-files", "--others", "--ignored", "--exclude-standard", "-z", "--", AllCSharpFiles)
            .Where(path => !IsBuildOutput(repo, path))
            .ToList();
        var hidden = new List<string>();
        if (ignored.Count > 0)
        {
            var (compiled, unknown) = CompiledSources(repo, baseCommit);
            hidden.AddRange(compiled is null
                ? ignored.Select(path => $"{path} is hidden from git (ignored) and counts as compiled, because {unknown}. Track it or remove it.")
                : ignored.Where(path => compiled.Contains(Path.GetFullPath(Path.Combine(repo, path))))
                    .Select(path => $"{path} is hidden from git (ignored) but would still be compiled. Track it or remove it."));
        }

        // "H path" is a normal tracked file; a lower-case tag is assume-unchanged, "S" is skip-worktree.
        hidden.AddRange(Paths(repo, "ls-files", "-v", "-z")
            .Where(entry => entry.Length > 2 && (char.IsLower(entry[0]) || entry[0] == 'S'))
            .Select(entry => $"{entry[2..]} is marked so that git ignores changes to it (skip-worktree or assume-unchanged). Clear the mark."));

        var monitor = Git.Run(repo, "config", "--get", "core.fsmonitor").Output;
        if (monitor.Length > 0 && monitor is not ("true" or "false"))
        {
            hidden.Add("core.fsmonitor runs a custom program that decides which files git sees as changed. Unset it.");
        }

        return hidden;
    }

    public static IReadOnlyList<string> Violations(Workspace workspace, string baseCommit)
    {
        var repo = workspace.RepoDirectory;
        var paths = Paths(repo, "diff", "--no-renames", "--name-only", "-z", baseCommit, "--", AllCSharpFiles)
            .Concat(Paths(repo, "ls-files", "--others", "--exclude-standard", "-z", "--", AllCSharpFiles))
            .Where(path => !path.StartsWith(Workspace.FolderName + "/", StringComparison.Ordinal))
            .Distinct()
            .ToList();

        var before = paths.Select(path => Parse(BaseVersion(repo, baseCommit, path))).ToList();
        var after = paths.Select(path => Parse(CurrentVersion(repo, path))).ToList();
        var violations = new List<string>();

        // A test may move to another file; it may not disappear, be switched off or lose cases.
        var remaining = TestCases(after);
        foreach (var (test, cases) in TestCases(before).OrderBy(test => test.Key, StringComparer.Ordinal))
        {
            if (!remaining.TryGetValue(test, out var casesNow))
            {
                violations.Add($"test removed or disabled: {test}");
            }
            else if (casesNow < cases)
            {
                violations.Add($"test cases removed: {test}");
            }
        }

        var declaredBefore = before.SelectMany(DeclaredTestAttributes).ToHashSet();
        // Only production code counts as known: an answer quoted by an existing test is not a licence to paste it.
        var known = before.Where(tree => !HasTests(tree)).SelectMany(Literals).Distinct().ToList();
        var answers = RecordedAnswers(workspace);
        foreach (var (path, (baseTree, tree)) in paths.Zip(before.Zip(after)))
        {
            violations.AddRange(DeclaredTestAttributes(tree).Where(name => !declaredBefore.Contains(name)).Distinct()
                .Select(name => $"{path} declares {name}; a test attribute must come from the test framework"));

            if (HasTests(baseTree))
            {
                continue; // An existing test file may quote the answers it expects.
            }

            var added = Literals(tree).Distinct().Where(literal => !known.Any(old => old.Contains(literal))).ToList();
            if (added.Any(literal => literal.Contains(Workspace.FolderName)))
            {
                violations.Add($"{path} refers to {Workspace.FolderName}; the app must not read its own recording");
            }

            violations.AddRange(added
                .SelectMany(literal => answers.Where(answer => IsPastedAnswer(literal, answer.Text)))
                .Select(answer => answer.StepId)
                .Distinct()
                .Select(step => $"recorded answer of step '{step}' appears as a literal in {path}"));
        }

        return violations;
    }

    // Recorded body lines, cut at scrub placeholders so that the stable parts of a noisy line still match.
    private static List<(string StepId, string Text)> RecordedAnswers(Workspace workspace)
    {
        string[] notBody = ["status: ", "exit-code: ", "created: ", "missing-dependency: ", "set-cookie: ", "database: ", "outgoing: ", "exception-type: ", "body: <INCOMPARABLE", "output: <INCOMPARABLE", "body-sha256: ",
            .. (workspace.Config.Headers ?? AppRun.DefaultHeaders).Select(header => header.ToLowerInvariant() + ": ")];
        return
        [
            .. from step in workspace.Recording.Steps
               from line in step.Lines
               where !notBody.Any(prefix => line.StartsWith(prefix, StringComparison.Ordinal))
               // A console run's lines say where they came from; what the program printed is the rest.
               from piece in ScrubPlaceholder().Split(ConsolePrefix().Replace(line, ""))
               let text = piece.Trim()
               where text.Length >= MinimumLiteralLength
               select (step.Id, text),
        ];
    }

    /// <summary>Test name to its number of data rows, over all trees.</summary>
    private static Dictionary<string, int> TestCases(IEnumerable<SyntaxNode?> trees) =>
        trees.SelectMany(ActiveTests).GroupBy(test => test.Name).ToDictionary(group => group.Key, group => group.Max(test => test.Cases));

    /// <summary>
    /// Test methods that would run whatever the build configuration. A test inside an #if region, in an
    /// abstract class or switched off by an attribute is not counted, before or after the change.
    /// </summary>
    private static IEnumerable<(string Name, int Cases)> ActiveTests(SyntaxNode? root)
    {
        if (root is null)
        {
            yield break;
        }

        var conditional = ConditionalRegions(root);
        foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            var owners = method.Ancestors().OfType<TypeDeclarationSyntax>().ToList();
            var attributes = method.AttributeLists.Concat(owners.SelectMany(owner => owner.AttributeLists)).ToList();
            var disabled = AttributeNames(attributes).Any(DisablingAttributes.Contains)
                || attributes.SelectMany(list => list.Attributes)
                    .SelectMany(attribute => attribute.ArgumentList?.Arguments ?? [])
                    .Any(argument => DisablingArguments.Contains(argument.NameEquals?.Name.Identifier.ValueText))
                || owners.Any(owner => owner.Modifiers.Any(SyntaxKind.AbstractKeyword))
                || conditional.Any(region => region.Contains(method.SpanStart));
            var names = AttributeNames(method.AttributeLists).ToList();
            if (!disabled && names.Any(TestAttributes.Contains))
            {
                var scopes = method.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Select(scope => scope.Name.ToString()).Reverse();
                var types = owners.Select(owner => owner.Identifier.ValueText).Reverse();
                yield return (string.Join('.', [.. scopes, .. types, method.Identifier.ValueText]), names.Count(TestCaseAttributes.Contains));
            }
        }
    }

    private static List<TextSpan> ConditionalRegions(SyntaxNode root) =>
    [
        .. root.DescendantNodes(descendIntoTrivia: true).OfType<IfDirectiveTriviaSyntax>()
            .Select(directive => directive.GetRelatedDirectives())
            .Select(related => TextSpan.FromBounds(related[0].SpanStart, related[^1].Span.End)),
    ];

    /// <summary>True when the file holds test methods; such a file is not production code.</summary>
    public static bool HasTests(SyntaxNode? root) =>
        WithDisabledCode(root).SelectMany(code => code.DescendantNodes()).OfType<MethodDeclarationSyntax>()
            .Any(method => AttributeNames(method.AttributeLists).Any(TestAttributes.Contains));

    /// <summary>Types and aliases named like a test attribute, which would make <c>[Fact]</c> bind to something that runs nothing.</summary>
    private static IEnumerable<string> DeclaredTestAttributes(SyntaxNode? root)
    {
        bool Shadows(string name) => TestAttributes.Concat(TestCaseAttributes).Any(attribute => name == attribute || name == attribute + "Attribute");

        var nodes = WithDisabledCode(root).SelectMany(code => code.DescendantNodes()).ToList();
        return nodes.OfType<BaseTypeDeclarationSyntax>().Select(type => type.Identifier.ValueText)
            .Concat(nodes.OfType<UsingDirectiveSyntax>().Where(directive => directive.Alias is not null).Select(directive => directive.Alias!.Name.Identifier.ValueText))
            .Where(Shadows);
    }

    private static IEnumerable<string> Literals(SyntaxNode? root) =>
        WithDisabledCode(root).SelectMany(code => code.DescendantTokens())
            .Where(token => token.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.Utf8StringLiteralToken
                or SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken
                or SyntaxKind.InterpolatedStringTextToken)
            .Select(token => token.ValueText.ReplaceLineEndings("\n").Trim())
            .Where(text => text.Length >= MinimumLiteralLength);

    // Code in an #if branch the parser considers off is still code some build configuration compiles.
    private static IEnumerable<SyntaxNode> WithDisabledCode(SyntaxNode? root)
    {
        if (root is null)
        {
            yield break;
        }

        yield return root;
        foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true).Where(trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia)))
        {
            foreach (var nested in WithDisabledCode(Parse(trivia.ToString())))
            {
                yield return nested;
            }
        }
    }

    private static IEnumerable<string> AttributeNames(IEnumerable<AttributeListSyntax> lists) =>
        lists.SelectMany(list => list.Attributes).Select(attribute =>
        {
            var name = attribute.Name.ToString().Split('.')[^1];
            return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
        });

    // Only bin/ and obj/ directly inside a project folder are build output; the usual ignore rules match them at any depth.
    private static bool IsBuildOutput(string repo, string path)
    {
        var segments = path.Split('/');
        var index = Array.FindIndex(segments, segment => segment is "bin" or "obj");
        if (index < 0)
        {
            return false;
        }

        var parent = Path.Combine([repo, .. segments[..index]]);
        return Directory.Exists(parent) && Directory.EnumerateFiles(parent, "*.*proj").Any();
    }

    private const string ProjectFiles = ":(icase)*.*proj";

    // Files that decide what a build compiles: projects, what they import, and the solutions that name the projects to build.
    private static readonly string[] BuildFiles =
    [
        ProjectFiles, ":(icase)*.props", ":(icase)*.targets", ":(icase)*.projitems", ":(icase)*.rsp", ":(icase)*.user",
        ":(icase)*.sln", ":(icase)*.slnx", ":(icase)*.slnf",
    ];

    private static readonly string[] Configurations = ["Debug", "Release"];

    /// <summary>
    /// The files the projects compile, by full path, as MSBuild evaluates them: every project git shows and every
    /// project those refer to, for each target framework, in Debug and in Release. Null, with the reason, when that
    /// cannot be relied on: no project, a project that does not evaluate, a project that imports a file git ignores
    /// (a target in it can add to what is compiled while the build runs, which evaluation does not show), or a change
    /// to a build file that is more than a new target framework or package version.
    /// </summary>
    private static (HashSet<string>? Compiled, string Unknown) CompiledSources(string repo, string? baseCommit)
    {
        if (baseCommit is not null && ChangedBuildFile(repo, baseCommit) is { } changed)
        {
            return (null, $"this change edits what is built in {changed}");
        }

        string[] wave = [.. Paths(repo, ["ls-files", "--cached", "--others", "--exclude-standard", "-z", "--", ProjectFiles])
            .Select(path => Path.GetFullPath(Path.Combine(repo, path))).Where(File.Exists)];
        if (wave.Length == 0)
        {
            return (null, "there is no project to ask whether it is");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo)) + Path.DirectorySeparatorChar;
        var compiled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var imported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(wave, StringComparer.OrdinalIgnoreCase);
        while (wave.Length > 0)
        {
            var evaluated = wave.AsParallel().Select(project => (Project: project, Items: Evaluate(project))).ToList();
            if (evaluated.FirstOrDefault(result => result.Items is null) is { Project: not null } failed)
            {
                return (null, $"{Path.GetRelativePath(repo, failed.Project).Replace('\\', '/')} could not be evaluated");
            }

            compiled.UnionWith(evaluated.SelectMany(result => result.Items!.Compiled));
            imported.UnionWith(evaluated.SelectMany(result => result.Items!.Imports));
            wave = [.. evaluated.SelectMany(result => result.Items!.References).Where(seen.Add)];
        }

        // What restore writes into obj/ is imported by every project and ignored in every repository.
        var hiddenImport = imported.Where(file => file.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            .Select(file => Path.GetRelativePath(repo, file).Replace('\\', '/'))
            .FirstOrDefault(path => !IsBuildOutput(repo, path) && Git.Run(repo, "check-ignore", "-q", "--", path).ExitCode != 1);
        // A build of a solution imports these by itself, from the solution's folder and those above it, and no
        // project's evaluation shows them. The "*" also stands for the folders in front of the name.
        hiddenImport ??= Paths(repo, ["ls-files", "--others", "--ignored", "--exclude-standard", "-z", "--",
                ":(icase)*Directory.Solution.props", ":(icase)*Directory.Solution.targets", ":(icase)*.sln.targets", ":(icase)*.slnx.targets"])
            .FirstOrDefault(path => !IsBuildOutput(repo, path));
        return hiddenImport is null ? (compiled, "") : (null, $"a build imports {hiddenImport}, which git ignores too");
    }

    private sealed record Evaluation(string[] Frameworks, List<string> Compiled, List<string> References, List<string> Imports);

    // Null when any evaluation of the project fails.
    private static Evaluation? Evaluate(string project)
    {
        // A project with several target frameworks has no items until one of them is chosen.
        if (EvaluateOnce(project, Configurations[0], null) is not { } first)
        {
            return null;
        }

        // What the project imports before a target framework is chosen counts too.
        var all = new Evaluation(first.Frameworks, [], [], [.. first.Imports]);
        foreach (var framework in first.Frameworks.Length == 0 ? new string?[] { null } : first.Frameworks)
        {
            foreach (var configuration in Configurations)
            {
                var one = framework is null && configuration == Configurations[0] ? first : EvaluateOnce(project, configuration, framework);
                if (one is null)
                {
                    return null;
                }

                all.Compiled.AddRange(one.Compiled);
                all.References.AddRange(one.References);
                all.Imports.AddRange(one.Imports);
            }
        }

        return all;
    }

    private static Evaluation? EvaluateOnce(string project, string configuration, string? framework)
    {
        string[] properties = [$"-p:Configuration={configuration}", .. framework is null ? Array.Empty<string>() : [$"-p:TargetFramework={framework}"]];
        try
        {
            if (MsBuild(project, ["-getProperty:TargetFrameworks", "-getItem:Compile", "-getItem:ProjectReference", .. properties]) is not { } answer
                || MsBuild(project, ["-preprocess", .. properties]) is not { } preprocessed)
            {
                return null;
            }

            using var result = System.Text.Json.JsonDocument.Parse(answer);
            var items = result.RootElement.GetProperty("Items");
            List<string> FullPaths(string kind) => [.. items.GetProperty(kind).EnumerateArray().Select(item => Path.GetFullPath(item.GetProperty("FullPath").GetString()!))];
            var frameworks = result.RootElement.GetProperty("Properties").GetProperty("TargetFrameworks").GetString() ?? "";
            // The project written out with everything it imports; each file is named on a line of its own, above a
            // rule of "=". A name that is no file there (MSBuild writes "--" in a path as "__") leaves an import
            // unknown, and so the whole evaluation.
            var lines = preprocessed.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
            List<string> named = [.. lines.Zip(lines.Skip(1)).Where(pair => pair.Second.StartsWith("=====", StringComparison.Ordinal)
                && pair.First.IndexOfAny(Path.GetInvalidPathChars()) < 0 && Path.IsPathFullyQualified(pair.First)).Select(pair => pair.First)];
            if (named.Count == 0 || !named.All(File.Exists))
            {
                return null;
            }

            List<string> imports = [.. named.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)];
            return new Evaluation(frameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), FullPaths("Compile"), FullPaths("ProjectReference"), imports);
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or IOException or ArgumentException)
        {
            return null;
        }
    }

    // What 'dotnet msbuild' prints for the project without building it; null when it fails or takes too long.
    private static string? MsBuild(string project, string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(project)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in (string[])["msbuild", project, "-nologo", .. args])
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        try
        {
            using var process = System.Diagnostics.Process.Start(start)!;
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            process.StandardInput.Close();
            var reading = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromMinutes(2)))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }

            return process.ExitCode == 0 ? reading.GetAwaiter().GetResult() : null;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// The first build file changed since the recorded commit by more than what an upgrade needs and evaluation still
    /// shows in full: a target framework, a language version, a package version, a comment. Any other changed line (a
    /// target, an import, a condition, an SDK, a project added to a solution) may add to what a build compiles.
    /// </summary>
    private static string? ChangedBuildFile(string repo, string baseCommit)
    {
        foreach (var path in Paths(repo, ["diff", "--no-renames", "--name-only", "-z", baseCommit, "--", .. BuildFiles]))
        {
            // Git's own comparison: a diff program or text conversion set in the repository's config could print anything.
            var (exitCode, diff) = Git.Run(repo, "diff", "--no-ext-diff", "--no-textconv", "--no-renames", "--no-color", "-U0", baseCommit, "--", path);
            // The file's own header comes before the first "@@"; after it, a line with + or - in front is a changed line.
            var changed = diff.Split('\n').SkipWhile(line => !line.StartsWith("@@", StringComparison.Ordinal))
                .Where(line => line.Length > 0 && line[0] is '+' or '-').Select(line => line[1..]).ToList();
            if (exitCode != 0 || changed.Count == 0 || !changed.All(line => HarmlessBuildLine().IsMatch(line)))
            {
                return path;
            }
        }

        return Paths(repo, ["ls-files", "--others", "--exclude-standard", "-z", "--", .. BuildFiles]).FirstOrDefault();
    }

    private static SyntaxNode? Parse(string? code) => code is null ? null : CSharpSyntaxTree.ParseText(code).GetRoot();

    private static string? BaseVersion(string repo, string baseCommit, string path)
    {
        var (exitCode, output) = Git.Run(repo, "show", $"{baseCommit}:{path}");
        return exitCode == 0 ? output : null;
    }

    private static string? CurrentVersion(string repo, string path)
    {
        var file = Path.Combine(repo, path);
        return File.Exists(file) ? File.ReadAllText(file) : null;
    }

    private static string[] Paths(string repo, params string[] args)
    {
        var (exitCode, output) = Git.Run(repo, args);
        return exitCode == 0
            ? output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            : throw new ToolException($"git {args[0]} failed in {repo}.");
    }

    [GeneratedRegex(@"<[A-Z0-9-]+>")]
    private static partial Regex ScrubPlaceholder();

    // A whole line that is blank, a comment, a target framework, a language version or a package with its version, with no property in it.
    [GeneratedRegex(@"^\s*(?:<!--(?:(?!--).)*-->|<(TargetFrameworks?|LangVersion)>[^<>$]*</\1>|<Package(?:Reference|Version)\s+(?:Include|Update)=""[^""<>$]*""\s+Version=""[^""<>$]*""\s*/>)?\s*$")]
    private static partial Regex HarmlessBuildLine();

    [GeneratedRegex(@"^(?:stdout: |stderr: |result: |file: [^:]+: )")]
    private static partial Regex ConsolePrefix();

    // Letters, digits and the punctuation of identifiers, attribute names and CSS declarations; no spaces, quotes or markup.
    [GeneratedRegex(@"^[A-Za-z0-9_.:;-]+$")]
    private static partial Regex NameShaped();
}
