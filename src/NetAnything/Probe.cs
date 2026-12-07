using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NetAnything;

/// <summary>
/// Measures how much a recording actually checks: plants small changes in a throwaway copy of the app,
/// one at a time, and reports which ones the recorded requests notice. It only informs; it never changes
/// the result of a gate, and it never touches the working tree.
/// </summary>
public static partial class Probe
{
    private sealed record Change(string Path, int Line, string Description, Func<string> NewText);

    private static readonly Dictionary<SyntaxKind, SyntaxKind> SwappedOperators = new()
    {
        [SyntaxKind.LessThanExpression] = SyntaxKind.LessThanOrEqualExpression,
        [SyntaxKind.LessThanOrEqualExpression] = SyntaxKind.LessThanExpression,
        [SyntaxKind.GreaterThanExpression] = SyntaxKind.GreaterThanOrEqualExpression,
        [SyntaxKind.GreaterThanOrEqualExpression] = SyntaxKind.GreaterThanExpression,
        [SyntaxKind.EqualsExpression] = SyntaxKind.NotEqualsExpression,
        [SyntaxKind.NotEqualsExpression] = SyntaxKind.EqualsExpression,
        [SyntaxKind.AddExpression] = SyntaxKind.SubtractExpression,
        [SyntaxKind.SubtractExpression] = SyntaxKind.AddExpression,
        [SyntaxKind.MultiplyExpression] = SyntaxKind.DivideExpression,
        [SyntaxKind.DivideExpression] = SyntaxKind.MultiplyExpression,
    };

    public static async Task<int> RunAsync(Workspace workspace, TextWriter output, IReadOnlyDictionary<string, string>? appEnvironment, int max, string? folder)
    {
        RequireRelativeStart(workspace);
        var copy = Path.Combine(Path.GetTempPath(), "net-anything-probe-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            CopyLastCommit(workspace.RepoDirectory, copy);
            if (Git.Run(workspace.RepoDirectory, "status", "--porcelain", "--untracked-files=all").Output.Length > 0)
            {
                output.WriteLine("note: probe works on the last commit; uncommitted changes are not part of it.");
            }

            // Everything, the recording included, comes from the commit that was copied.
            var copied = new Workspace(copy);
            Behaviour.RepoPath.Value = copy;
            var recording = copied.Recording;
            copied.Config.Compare?.Validate();
            // Build servers started from the copy would keep its files open after the run.
            var environment = new Dictionary<string, string>(appEnvironment ?? new Dictionary<string, string>())
            {
                ["MSBUILDDISABLENODEREUSE"] = "1",
                ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
                ["UseSharedCompilation"] = "false",
            };

            async Task<IReadOnlyList<StepDiff>> DifferencesAsync() =>
                Behaviour.Diff(recording.Steps, Behaviour.Views((await AppRun.ReplayAsync(copied, environment, copied.Outgoing, changedApp: true)).Responses, copied.ScrubRules, copied.Config.Compare, current: true));

            var unchanged = await DifferencesAsync();
            if (unchanged.Count > 0)
            {
                output.WriteLine($"FAIL: the unchanged copy of the last commit does not pass the gate ({string.Join(", ", unchanged.Select(diff => diff.StepId))}).");
                Commands.WriteDiffs(output, unchanged);
                output.WriteLine("probe can only tell caught from missed when the starting point passes.");
                output.WriteLine("The copy is a clone in another folder, without the files git does not track: an app whose output depends on either differs there.");
                return 1;
            }

            var changes = Candidates(copy, folder)
                .OrderBy(change => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{change.Path}:{change.Line}:{change.Description}"))), StringComparer.Ordinal)
                .Take(max)
                .OrderBy(change => change.Path, StringComparer.Ordinal).ThenBy(change => change.Line)
                .ToList();
            if (changes.Count == 0)
            {
                output.WriteLine("probe found no place to plant a change. Check --in, or that the C# source is tracked by git.");
                return 1;
            }

            int caught = 0, missed = 0, invalid = 0;
            foreach (var change in changes)
            {
                var file = Path.Combine(copy, change.Path);
                var original = await File.ReadAllBytesAsync(file);
                await File.WriteAllTextAsync(file, change.NewText());
                string verdict;
                try
                {
                    var differences = await DifferencesAsync();
                    verdict = differences.Count > 0 ? "caught " : "MISSED ";
                    caught += differences.Count > 0 ? 1 : 0;
                    missed += differences.Count > 0 ? 0 : 1;
                }
                catch (AppStartException)
                {
                    // Does not compile or does not start: this change says nothing about the recording.
                    verdict = "invalid";
                    invalid++;
                }
                catch (ToolException)
                {
                    // The app started and then broke (it exited, or its database is gone): the change was noticed.
                    verdict = "caught ";
                    caught++;
                }
                finally
                {
                    await File.WriteAllBytesAsync(file, original);
                }

                output.WriteLine($"{verdict}  {change.Path}:{change.Line}  {change.Description}");
            }

            // A database or port that went away half-way would look like "caught" or "invalid" from then on.
            if ((await DifferencesAsync()).Count > 0)
            {
                output.WriteLine("FAIL: the unchanged copy no longer passes the gate. Something outside the code changed during the probe; the lines above are not reliable.");
                return 1;
            }

            output.WriteLine($"Caught {caught} of {caught + missed} planted changes" + (invalid > 0 ? $" ({invalid} more did not build or start and are not counted)." : "."));
            if (missed > 0)
            {
                output.WriteLine("A MISSED line is code whose behaviour no recorded request checks: add a request that reaches it, then record again.");
                output.WriteLine("probe cannot tell whether a file belongs to the app that was started; use --in <folder> to leave other projects out.");
            }

            return 0;
        }
        finally
        {
            try
            {
                if (Directory.Exists(copy))
                {
                    // Git marks some of its files read-only, which stops a delete on Windows. Links are not followed.
                    foreach (var file in Directory.EnumerateFiles(copy, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                    }

                    Directory.Delete(copy, recursive: true);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                output.WriteLine($"note: the copy at {copy} could not be removed; delete it by hand.");
            }
        }
    }

    // Settings of the repository itself that decide what a checkout writes: the copy has to get the files the recording was made from.
    private static readonly string[] CheckoutSettings = ["core.autocrlf", "core.eol", "core.symlinks", "core.filemode", "core.longpaths"];

    /// <summary>
    /// A clone of the last commit that borrows the repository's objects instead of copying them. A clone, not a git
    /// worktree: there .git is a file, and an app that looks for the folder would not find its repository. The
    /// repository itself is only read.
    /// </summary>
    private static void CopyLastCommit(string repo, string copy)
    {
        var (found, commit) = Git.Run(repo, "rev-parse", "--verify", "HEAD^{commit}");
        if (found != 0 || Git.Run(repo, "clone", "--shared", "--no-checkout", "--quiet", repo, copy).ExitCode != 0)
        {
            throw new ToolException("probe could not create a copy of the code with git clone.");
        }

        foreach (var setting in CheckoutSettings)
        {
            var (isSet, value) = Git.Run(repo, "config", "--local", "--get", setting);
            if (isSet == 0)
            {
                Git.Run(copy, "config", setting, value);
            }
        }

        if (Git.Run(copy, "checkout", "--detach", "--quiet", commit).ExitCode != 0)
        {
            throw new ToolException("probe could not create a copy of the code with git clone.");
        }
    }

    // An absolute path into the working tree would make the copy start the unchanged code and write build output there.
    private static void RequireRelativeStart(Workspace workspace)
    {
        // probe plants its changes in the app that a gate would start.
        var config = workspace.Config;
        var root = Path.GetFullPath(workspace.RepoDirectory).Replace('\\', '/').TrimEnd('/');
        // A library is built and loaded from paths in the config; a program is started by a command.
        StartConfig[] commands = [.. new[] { config.StartAfter ?? config.Start, config.Build }.OfType<StartConfig>()];
        string[] parts =
        [
            .. commands.SelectMany(command => new[] { command.Command, command.WorkingDirectory ?? "" }.Concat(command.Args ?? [])),
            .. new[] { config.AssemblyAfter ?? config.Assembly }.OfType<string>(),
        ];
        if (parts.Any(value => value.Replace('\\', '/').Contains(root, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ToolException("The start command uses an absolute path into this folder, so a copy would still run the code here. Use paths relative to the repository root.");
        }
    }

    private static IEnumerable<Change> Candidates(string copy, string? folder)
    {
        foreach (var path in AppFiles(copy, folder, "*.cs"))
        {
            var text = File.ReadAllText(Path.Combine(copy, path));
            var root = CSharpSyntaxTree.ParseText(text).GetRoot();
            if (IsAppCode(root, text))
            {
                foreach (var (node, replacement, description) in Replacements(root))
                {
                    yield return new Change(path, node.GetLocation().GetLineSpan().StartLinePosition.Line + 1, description,
                        () => root.ReplaceNode(node, replacement.WithTriviaFrom(node)).ToFullString());
                }
            }
        }
    }

    /// <summary>
    /// Tracked files of the app, by git pattern: nothing of a test project, a migration, the recording or a generated
    /// file. <paramref name="folder"/> limits them to one folder of the repository.
    /// </summary>
    internal static IEnumerable<string> AppFiles(string repo, string? folder, params string[] patterns)
    {
        var prefix = folder?.Replace('\\', '/').Trim('/') + "/";
        var (exitCode, listing) = Git.Run(repo, ["ls-files", "-z", "--", .. patterns.Select(pattern => ":(icase)" + pattern)]);
        var testProjects = new Dictionary<string, bool>();
        return (exitCode == 0 ? listing.Split('\0', StringSplitOptions.RemoveEmptyEntries) : []).Where(path =>
            (folder is null || path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            && !path.StartsWith(Workspace.FolderName + "/", StringComparison.Ordinal)
            && !path.Split('/').Contains("Migrations", StringComparer.OrdinalIgnoreCase)
            && !GeneratedFileName().IsMatch(path)
            // A tracked file may be deleted in a working tree that is read as it is.
            && File.Exists(Path.Combine(repo, path))
            && !InTestProject(repo, path, testProjects));
    }

    /// <summary>False for a file that holds tests or says it was generated.</summary>
    internal static bool IsAppCode(SyntaxNode root, string text) =>
        !SourceChecks.HasTests(root) && !text.Contains("<auto-generated", StringComparison.OrdinalIgnoreCase);

    // Helpers in a test project are never part of the app, even when the file itself holds no test.
    private static bool InTestProject(string copy, string path, Dictionary<string, bool> known)
    {
        for (var folder = Path.GetDirectoryName(path); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            if (!known.TryGetValue(folder, out var isTestProject))
            {
                var projects = Directory.EnumerateFiles(Path.Combine(copy, folder), "*.*proj").ToList();
                if (projects.Count == 0)
                {
                    continue;
                }

                known[folder] = isTestProject = projects.Any(project => TestFramework().IsMatch(File.ReadAllText(project)));
            }

            return isTestProject;
        }

        return false;
    }

    private static IEnumerable<(SyntaxNode Node, SyntaxNode Replacement, string Description)> Replacements(SyntaxNode root)
    {
        // Attribute arguments and constants feed the compiler, not a request.
        bool Skipped(SyntaxNode node) => node.Ancestors().Any(ancestor => ancestor is AttributeSyntax or EnumMemberDeclarationSyntax or ParameterSyntax
            || (ancestor is BaseFieldDeclarationSyntax field && field.Modifiers.Any(SyntaxKind.ConstKeyword))
            || (ancestor is LocalDeclarationStatementSyntax local && local.Modifiers.Any(SyntaxKind.ConstKeyword)));

        foreach (var node in root.DescendantNodes().Where(node => !Skipped(node)))
        {
            switch (node)
            {
                case BinaryExpressionSyntax binary when SwappedOperators.TryGetValue(binary.Kind(), out var swapped)
                    && !binary.DescendantNodesAndSelf().Any(part => part.Kind() is SyntaxKind.StringLiteralExpression or SyntaxKind.InterpolatedStringExpression or SyntaxKind.NullLiteralExpression):
                    var replacement = SyntaxFactory.BinaryExpression(swapped, binary.Left, binary.Right);
                    // Keep the spacing around the operator: "a+ -b" must not become "a--b".
                    replacement = replacement.WithOperatorToken(replacement.OperatorToken.WithTriviaFrom(binary.OperatorToken));
                    yield return (binary, replacement, $"{binary.OperatorToken.Text} → {replacement.OperatorToken.Text}");
                    break;
                case LiteralExpressionSyntax literal when literal.Kind() is SyntaxKind.TrueLiteralExpression or SyntaxKind.FalseLiteralExpression:
                    var flipped = literal.IsKind(SyntaxKind.TrueLiteralExpression) ? SyntaxKind.FalseLiteralExpression : SyntaxKind.TrueLiteralExpression;
                    yield return (literal, SyntaxFactory.LiteralExpression(flipped), $"{literal.Token.Text} → {(flipped == SyntaxKind.TrueLiteralExpression ? "true" : "false")}");
                    break;
                case LiteralExpressionSyntax { Token.Value: int number } literal when literal.IsKind(SyntaxKind.NumericLiteralExpression) && number < int.MaxValue:
                    yield return (literal, SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(number + 1)), $"{number} → {number + 1}");
                    break;
                case ExpressionStatementSyntax { Expression: InvocationExpressionSyntax or AwaitExpressionSyntax { Expression: InvocationExpressionSyntax } } statement
                    when statement.Parent is BlockSyntax && !OnlyReports(statement):
                    // Normalised before it is cut, so that the same code gives the same selection whatever its line endings.
                    var text = Whitespace().Replace(statement.ToString(), " ");
                    yield return (statement, SyntaxFactory.EmptyStatement(), $"removed: {(text.Length > 60 ? text[..60] + "..." : text)}");
                    break;
            }
        }
    }

    // Removing a log or console line cannot change what a request returns or stores; it would always be "missed".
    private static bool OnlyReports(ExpressionStatementSyntax statement)
    {
        var invocation = statement.Expression as InvocationExpressionSyntax ?? (InvocationExpressionSyntax)((AwaitExpressionSyntax)statement.Expression).Expression;
        var called = invocation.Expression.ToString();
        var method = called.Split('.')[^1];
        return method.StartsWith("Log", StringComparison.Ordinal)
            || called.Contains("logger", StringComparison.OrdinalIgnoreCase)
            || called.StartsWith("Console.", StringComparison.Ordinal)
            || called.StartsWith("Debug.", StringComparison.Ordinal)
            || called.StartsWith("Trace.", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\.(g|g\.i|generated|designer)\.cs$", RegexOptions.IgnoreCase)]
    private static partial Regex GeneratedFileName();

    [GeneratedRegex(@"Microsoft\.NET\.Test\.Sdk|xunit|nunit|MSTest", RegexOptions.IgnoreCase)]
    private static partial Regex TestFramework();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
