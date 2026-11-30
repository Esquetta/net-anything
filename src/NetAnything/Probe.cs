using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NetAnything;

/// <summary>
/// Measures how much a recording actually checks: plants small changes in a throwaway copy of the app,
/// one at a time, and reports which ones the recorded requests notice. It only informs; it never changes
/// the result of a gate, and it never touches the working tree.
/// </summary>
public static class Probe
{
    private sealed record Change(string Path, int Line, string Description, string NewText);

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
        var recording = workspace.Recording;
        var copy = Path.Combine(Path.GetTempPath(), "net-anything-probe-" + Guid.NewGuid().ToString("N")[..8]);
        if (Git.Run(workspace.RepoDirectory, "worktree", "add", "--detach", "--quiet", copy, "HEAD").ExitCode != 0)
        {
            throw new ToolException("probe could not create a copy of the code with git worktree.");
        }

        try
        {
            if (Git.Run(workspace.RepoDirectory, "status", "--porcelain", "--untracked-files=all").Output.Length > 0)
            {
                output.WriteLine("note: probe works on the last commit; uncommitted changes are not part of it.");
            }

            var copied = new Workspace(copy);
            // Build servers started from the copy would keep its files open after the run.
            var environment = new Dictionary<string, string>(appEnvironment ?? new Dictionary<string, string>())
            {
                ["MSBUILDDISABLENODEREUSE"] = "1",
                ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
                ["UseSharedCompilation"] = "false",
            };

            async Task<IReadOnlyList<StepDiff>> DifferencesAsync() =>
                Behaviour.Diff(recording.Steps, Behaviour.Views((await AppRun.ReplayAsync(copied, environment, copied.Outgoing)).Responses, copied.ScrubRules));

            var unchanged = await DifferencesAsync();
            if (unchanged.Count > 0)
            {
                output.WriteLine($"FAIL: the unchanged copy of the last commit does not pass the gate ({string.Join(", ", unchanged.Select(diff => diff.StepId))}).");
                output.WriteLine("probe can only tell caught from missed when the starting point passes.");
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
                await File.WriteAllTextAsync(file, change.NewText);
                string verdict;
                try
                {
                    var differences = await DifferencesAsync();
                    verdict = differences.Count > 0 ? "caught " : "MISSED ";
                    caught += differences.Count > 0 ? 1 : 0;
                    missed += differences.Count > 0 ? 0 : 1;
                }
                catch (ToolException)
                {
                    // Does not compile or does not start: this change says nothing about the recording.
                    verdict = "invalid";
                    invalid++;
                }
                finally
                {
                    await File.WriteAllBytesAsync(file, original);
                }

                output.WriteLine($"{verdict}  {change.Path}:{change.Line}  {change.Description}");
            }

            output.WriteLine($"Caught {caught} of {caught + missed} planted changes" + (invalid > 0 ? $" ({invalid} more did not build or start and are not counted)." : "."));
            if (missed > 0)
            {
                output.WriteLine("Each MISSED line is code whose behaviour no recorded request checks. Add a request that reaches it, then record again.");
            }

            return 0;
        }
        finally
        {
            if (Git.Run(workspace.RepoDirectory, "worktree", "remove", "--force", copy).ExitCode != 0)
            {
                try
                {
                    Directory.Delete(copy, recursive: true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    output.WriteLine($"note: the copy at {copy} could not be removed; delete it by hand.");
                }

                Git.Run(workspace.RepoDirectory, "worktree", "prune");
            }
        }
    }

    private static IEnumerable<Change> Candidates(string copy, string? folder)
    {
        var prefix = folder?.Replace('\\', '/').Trim('/') + "/";
        var (exitCode, listing) = Git.Run(copy, "ls-files", "-z", "--", ":(icase)*.cs");
        foreach (var path in exitCode == 0 ? listing.Split('\0', StringSplitOptions.RemoveEmptyEntries) : [])
        {
            var skipped = (folder is not null && !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                || path.StartsWith(Workspace.FolderName + "/", StringComparison.Ordinal)
                || path.Split('/').Contains("Migrations")
                || path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase);
            if (skipped)
            {
                continue;
            }

            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(copy, path))).GetRoot();
            if (SourceChecks.HasTests(root))
            {
                continue;
            }

            foreach (var (node, replacement, description) in Replacements(root))
            {
                yield return new Change(path, node.GetLocation().GetLineSpan().StartLinePosition.Line + 1, description,
                    root.ReplaceNode(node, replacement.WithTriviaFrom(node)).ToFullString());
            }
        }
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
                    yield return (binary, replacement, $"{binary.OperatorToken.Text} → {replacement.OperatorToken.Text}");
                    break;
                case LiteralExpressionSyntax literal when literal.Kind() is SyntaxKind.TrueLiteralExpression or SyntaxKind.FalseLiteralExpression:
                    var flipped = literal.IsKind(SyntaxKind.TrueLiteralExpression) ? SyntaxKind.FalseLiteralExpression : SyntaxKind.TrueLiteralExpression;
                    yield return (literal, SyntaxFactory.LiteralExpression(flipped), $"{literal.Token.Text} → {SyntaxFacts.GetText(flipped == SyntaxKind.TrueLiteralExpression ? SyntaxKind.TrueKeyword : SyntaxKind.FalseKeyword)}");
                    break;
                case LiteralExpressionSyntax { Token.Value: int number } literal when literal.IsKind(SyntaxKind.NumericLiteralExpression) && number < int.MaxValue:
                    yield return (literal, SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(number + 1)), $"{number} → {number + 1}");
                    break;
                case ExpressionStatementSyntax { Expression: InvocationExpressionSyntax or AwaitExpressionSyntax { Expression: InvocationExpressionSyntax } } statement
                    when statement.Parent is BlockSyntax:
                    var text = statement.ToString();
                    yield return (statement, SyntaxFactory.EmptyStatement(), $"removed: {(text.Length > 60 ? text[..60] + "..." : text).ReplaceLineEndings(" ")}");
                    break;
            }
        }
    }
}
