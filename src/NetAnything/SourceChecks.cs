using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NetAnything;

/// <summary>
/// Reads the code change between the recorded commit and the working tree and refuses the two cheap ways
/// to make a gate pass without preserving behaviour: removing tests, and pasting recorded answers into code.
/// </summary>
public static class SourceChecks
{
    /// <summary>Shorter literals are too common in ordinary code to be evidence of a pasted answer.</summary>
    public const int MinimumLiteralLength = 12;

    private static readonly string[] TestAttributes = ["Fact", "Theory", "Test", "TestMethod", "DataTestMethod", "TestCase", "TestCaseSource"];
    private static readonly string[] DisablingAttributes = ["Ignore", "Explicit"];
    private static readonly string[] DisablingArguments = ["Skip", "Ignore", "IgnoreReason", "Explicit"];

    /// <summary>C# files that would be compiled but that git cannot see, so no other check covers them.</summary>
    public static IReadOnlyList<string> HiddenSources(string repo) =>
    [
        .. Lines(repo, "ls-files", "--others", "--ignored", "--exclude-standard", "--", "*.cs")
            .Where(path => !path.Split('/').Any(segment => segment is "bin" or "obj"))
            .Select(path => $"{path} is hidden from git (ignored) but would still be compiled. Track it or remove it."),
    ];

    public static IReadOnlyList<string> Violations(Workspace workspace, string baseCommit)
    {
        var repo = workspace.RepoDirectory;
        var paths = Lines(repo, "diff", "--no-renames", "--name-only", baseCommit, "--", "*.cs")
            .Concat(Lines(repo, "ls-files", "--others", "--exclude-standard", "--", "*.cs"))
            .Where(path => !path.StartsWith(Workspace.FolderName + "/", StringComparison.Ordinal))
            .Distinct()
            .ToList();

        var before = paths.Select(path => Parse(BaseVersion(repo, baseCommit, path))).ToList();
        var after = paths.Select(path => Parse(CurrentVersion(repo, path))).ToList();

        // A test may move to another file; it may not disappear.
        var remaining = after.SelectMany(ActiveTests).ToHashSet();
        var violations = before.SelectMany(ActiveTests).Distinct().Where(test => !remaining.Contains(test))
            .Order(StringComparer.Ordinal)
            .Select(test => $"test removed or disabled: {test}")
            .ToList();

        var knownLiterals = before.SelectMany(Literals).ToHashSet();
        var answers = RecordedAnswers(workspace);
        foreach (var (path, tree) in paths.Zip(after))
        {
            if (HasTests(tree))
            {
                continue; // A test may quote the answer it expects.
            }

            var pasted = Literals(tree).Where(literal => !knownLiterals.Contains(literal))
                .SelectMany(literal => answers.Where(answer => answer.Text.Contains(literal) || literal.Contains(answer.Text)))
                .Select(answer => answer.StepId)
                .Distinct();
            violations.AddRange(pasted.Select(step => $"recorded answer of step '{step}' appears as a literal in {path}"));
        }

        return violations;
    }

    private static List<(string StepId, string Text)> RecordedAnswers(Workspace workspace)
    {
        string[] notBody = ["status: ", "set-cookie: ", "exception-type: ", "body: <INCOMPARABLE", "body-sha256: ",
            .. (workspace.Config.Headers ?? AppRun.DefaultHeaders).Select(header => header.ToLowerInvariant() + ": ")];
        return
        [
            .. from step in workspace.Recording.Steps
               from line in step.Lines
               let text = line.Trim()
               where text.Length >= MinimumLiteralLength && !notBody.Any(prefix => line.StartsWith(prefix, StringComparison.Ordinal))
               select (step.Id, text),
        ];
    }

    private static IEnumerable<string> Literals(SyntaxNode? root) =>
        (root?.DescendantTokens() ?? [])
            .Where(token => token.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.Utf8StringLiteralToken
                or SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken
                or SyntaxKind.InterpolatedStringTextToken)
            .Select(token => token.ValueText.Trim())
            .Where(text => text.Length >= MinimumLiteralLength);

    private static bool HasTests(SyntaxNode? root) =>
        (root?.DescendantNodes() ?? []).OfType<MethodDeclarationSyntax>().Any(method => AttributeNames(method.AttributeLists).Any(TestAttributes.Contains));

    /// <summary>Full names of test methods that would actually run.</summary>
    private static IEnumerable<string> ActiveTests(SyntaxNode? root)
    {
        foreach (var method in (root?.DescendantNodes() ?? []).OfType<MethodDeclarationSyntax>())
        {
            var owners = method.Ancestors().OfType<TypeDeclarationSyntax>().ToList();
            var attributes = method.AttributeLists.Concat(owners.SelectMany(owner => owner.AttributeLists)).ToList();
            var disabled = AttributeNames(attributes).Any(DisablingAttributes.Contains)
                || attributes.SelectMany(list => list.Attributes)
                    .SelectMany(attribute => attribute.ArgumentList?.Arguments ?? [])
                    .Any(argument => DisablingArguments.Contains(argument.NameEquals?.Name.Identifier.ValueText));
            if (!disabled && AttributeNames(method.AttributeLists).Any(TestAttributes.Contains))
            {
                var scopes = method.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Select(scope => scope.Name.ToString()).Reverse();
                var types = owners.Select(owner => owner.Identifier.ValueText).Reverse();
                yield return string.Join('.', [.. scopes, .. types, method.Identifier.ValueText]);
            }
        }
    }

    private static IEnumerable<string> AttributeNames(IEnumerable<AttributeListSyntax> lists) =>
        lists.SelectMany(list => list.Attributes).Select(attribute =>
        {
            var name = attribute.Name.ToString().Split('.')[^1];
            return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
        });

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

    private static string[] Lines(string repo, params string[] args)
    {
        var (exitCode, output) = Git.Run(repo, ["-c", "core.quotepath=off", .. args]);
        return exitCode == 0
            ? output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : throw new ToolException($"git {args[0]} failed in {repo}.");
    }
}
