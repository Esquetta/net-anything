using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NetAnything;

/// <summary>
/// One route the source declares. <see cref="Verb"/> is null for any method. <see cref="Patterns"/> are the route
/// templates that reach it, the one to show first. <see cref="AnyPrefix"/>: the route is added to a builder handed in
/// from elsewhere, so what comes before the pattern is not known. <see cref="Handler"/>: a named handler of a Razor page.
/// </summary>
public sealed partial record Route(string? Verb, string[] Patterns, string Where, bool AnyPrefix = false, string? Handler = null, bool Conventional = false)
{
    public string Display => $"{Verb ?? "ANY",-7}{(AnyPrefix ? "..." : "")}{Patterns[0]}{(Handler is null ? "" : "?handler=" + Handler)}";

    /// <summary>True when a request with this method and path (as a step writes it) is served by the route.</summary>
    public bool Serves(string method, string path)
    {
        if (Verb is not null && !Verb.Equals(method, StringComparison.OrdinalIgnoreCase) && !(Verb == "GET" && method.Equals("HEAD", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var query = path.Contains('?') ? path[(path.IndexOf('?') + 1)..].Split('#')[0] : "";
        var segments = path.Split('?', '#')[0].Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (Handler is not null
            && !query.Split('&').Any(pair => pair.Equals("handler=" + Handler, StringComparison.OrdinalIgnoreCase))
            && !(segments.Length > 0 && segments[^1].Equals(Handler, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return Patterns.Select(pattern => pattern.Split('/', StringSplitOptions.RemoveEmptyEntries)).Any(template =>
            Enumerable.Range(0, AnyPrefix ? segments.Length + 1 : 1).Any(skipped => Matches(template, segments[skipped..])));
    }

    private static bool Matches(string[] template, string[] segments)
    {
        for (var index = 0; index < template.Length; index++)
        {
            var part = template[index];
            if (part.StartsWith("{*", StringComparison.Ordinal))
            {
                return true;
            }

            if (index >= segments.Length)
            {
                // Only parameters that may be left out can follow the end of the path.
                return template[index..].All(rest => OptionalParameter().IsMatch(rest));
            }

            // {id} takes any one segment; {id:int} a number, or a value an earlier step captured. Names are compared
            // without case and hyphens: an app may be set up to serve MyOrders as my-orders, which the source of the
            // action does not show.
            var expression = "^" + string.Concat(Parameter().Split(part).Select((text, at) => at % 2 == 0
                ? Regex.Escape(text.Replace("-", ""))
                : NumberConstraint().IsMatch(text) ? @"(\d+|\{\{\w+\}\})" : ".+")) + "$";
            if (!Regex.IsMatch(segments[index].Replace("-", ""), expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                return false;
            }
        }

        return segments.Length == template.Length;
    }

    [GeneratedRegex(@"(\{[^}]*\})")]
    private static partial Regex Parameter();

    [GeneratedRegex(@"^\{[^}]*(\?|=[^}]*)\}$")]
    private static partial Regex OptionalParameter();

    [GeneratedRegex(@":(int|long)\b")]
    private static partial Regex NumberConstraint();
}

/// <summary>
/// Reads the routes of an ASP.NET Core app from its source: Map* calls with a literal pattern, controller actions,
/// Razor pages and routable components. Nothing is run. A route added in another way is not seen.
/// </summary>
public static partial class Routes
{
    private static readonly Dictionary<string, string?> MapCalls = new()
    {
        ["MapGet"] = "GET", ["MapPost"] = "POST", ["MapPut"] = "PUT", ["MapDelete"] = "DELETE", ["MapPatch"] = "PATCH",
        ["MapHealthChecks"] = "GET", ["MapMethods"] = null,
    };

    private static readonly Dictionary<string, string> VerbAttributes = new()
    {
        ["HttpGet"] = "GET", ["HttpPost"] = "POST", ["HttpPut"] = "PUT", ["HttpDelete"] = "DELETE",
        ["HttpPatch"] = "PATCH", ["HttpHead"] = "HEAD", ["HttpOptions"] = "OPTIONS",
    };

    /// <param name="Unreadable">Places where a route is added with a pattern that is not written as a literal.</param>
    public sealed record Found(IReadOnlyList<Route> Routes, IReadOnlyList<string> Unreadable);

    public static Found Find(string repo, string? folder)
    {
        var routes = new List<Route>();
        var unreadable = new List<string>();
        var files = new List<(string Path, SyntaxNode Root)>();
        foreach (var path in Probe.AppFiles(repo, folder, "*.cs"))
        {
            var text = File.ReadAllText(Path.Combine(repo, path));
            var root = CSharpSyntaxTree.ParseText(text).GetRoot();
            if (Probe.IsAppCode(root, text))
            {
                files.Add((path, root));
            }
        }

        // A base class, or another part of a partial class, may carry the route of a controller from another file.
        var classes = files.SelectMany(file => file.Root.DescendantNodes().OfType<ClassDeclarationSyntax>()).ToLookup(type => type.Identifier.ValueText);
        foreach (var (path, root) in files)
        {
            string Where(SyntaxNode node) => $"{path}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";

            foreach (var type in root.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(type => IsController(type, classes)))
            {
                routes.AddRange(Actions(type, classes, Where, unreadable));
            }

            foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (call.Expression is not MemberAccessExpressionSyntax access || !MapCalls.TryGetValue(access.Name.Identifier.ValueText, out var verb)
                    || call.ArgumentList.Arguments.Count < (access.Name.Identifier.ValueText == "MapHealthChecks" ? 1 : 2))
                {
                    continue;
                }

                if (Literal(call.ArgumentList.Arguments[0].Expression) is not { } pattern)
                {
                    unreadable.Add(Where(call));
                    continue;
                }

                var (prefix, anyPrefix) = Prefix(access.Expression, 0);
                string?[] verbs = [verb];
                if (access.Name.Identifier.ValueText == "MapMethods")
                {
                    var named = call.ArgumentList.Arguments[1].DescendantNodesAndSelf().Select(Literal).OfType<string>().Select(name => name.ToUpperInvariant()).ToArray();
                    verbs = named.Length > 0 ? [.. named] : [null];
                }

                // Without a name of its own, a pattern on a builder from elsewhere ("/", "/{id}") would fit any path.
                if (anyPrefix && !Join(prefix, pattern).Split('/').Any(part => part.Length > 0 && !part.StartsWith('{')))
                {
                    unreadable.Add(Where(call));
                    continue;
                }

                routes.AddRange(verbs.Select(each => new Route(each, [Join(prefix, pattern)], Where(call), anyPrefix)));
            }
        }

        foreach (var path in Probe.AppFiles(repo, folder, "*.cshtml", "*.razor"))
        {
            routes.AddRange(path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)
                ? ComponentPage().Matches(File.ReadAllText(Path.Combine(repo, path))).Select(match => new Route("GET", [Join("", match.Groups[1].Value)], path))
                : RazorPage(repo, path));
        }

        return new Found([.. routes.OrderBy(route => route.Patterns[0], StringComparer.OrdinalIgnoreCase).ThenBy(route => route.Verb, StringComparer.Ordinal)], unreadable);
    }

    private static IEnumerable<ClassDeclarationSyntax> Chain(ClassDeclarationSyntax type, ILookup<string, ClassDeclarationSyntax> classes)
    {
        var current = type;
        for (var depth = 0; depth < 10 && current is not null; depth++)
        {
            var parts = Parts(current, classes);
            foreach (var part in parts)
            {
                yield return part;
            }

            // Of two classes with the name of the base, the one in the same namespace is meant.
            var space = Namespace(current);
            var bases = parts.Select(BaseName).FirstOrDefault(found => found is not null) is { } name ? classes[name].ToList() : [];
            current = bases.FirstOrDefault(found => Namespace(found) == space) ?? bases.FirstOrDefault();
        }
    }

    // A class and the other parts of it: two classes that only share a name (HomeController of the app and of an area) are not one.
    private static List<ClassDeclarationSyntax> Parts(ClassDeclarationSyntax type, ILookup<string, ClassDeclarationSyntax> classes) =>
        !type.Modifiers.Any(SyntaxKind.PartialKeyword) ? [type]
        : [.. classes[type.Identifier.ValueText].Where(other => other.Modifiers.Any(SyntaxKind.PartialKeyword) && Namespace(other) == Namespace(type)
            && other.TypeParameterList?.Parameters.Count == type.TypeParameterList?.Parameters.Count)];

    private static string Namespace(SyntaxNode node) =>
        string.Join(".", node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(space => space.Name.ToString()));

    // The class a type derives from, by its plain name: "Controller" for Mvc.Controller, "Base" for Base<T>.
    private static string? BaseName(ClassDeclarationSyntax type) => type.BaseList?.Types.FirstOrDefault()?.Type switch
    {
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        _ => null,
    };

    private static IEnumerable<AttributeSyntax> Attributes(MemberDeclarationSyntax member, string name) =>
        member.AttributeLists.SelectMany(list => list.Attributes).Where(attribute => AttributeName(attribute) == name);

    private static string AttributeName(AttributeSyntax attribute)
    {
        var name = (attribute.Name is QualifiedNameSyntax qualified ? qualified.Right : attribute.Name as SimpleNameSyntax)?.Identifier.ValueText ?? "";
        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
    }

    private static bool IsController(ClassDeclarationSyntax type, ILookup<string, ClassDeclarationSyntax> classes)
    {
        // A generic class is no controller, whatever its name.
        // The modifiers may stand on another part of the class.
        var modifiers = Parts(type, classes).SelectMany(part => part.Modifiers).ToList();
        if (!modifiers.Any(modifier => modifier.IsKind(SyntaxKind.PublicKeyword)) || modifiers.Any(modifier => modifier.IsKind(SyntaxKind.AbstractKeyword)) || modifiers.Any(modifier => modifier.IsKind(SyntaxKind.StaticKeyword))
            || type.TypeParameterList is not null || Attributes(type, "NonController").Any())
        {
            return false;
        }

        var chain = Chain(type, classes).ToList();
        return type.Identifier.ValueText.EndsWith("Controller", StringComparison.Ordinal)
            || chain.Any(link => BaseName(link)?.EndsWith("Controller", StringComparison.Ordinal) == true || BaseName(link) == "ControllerBase"
                || Attributes(link, "ApiController").Any() || Attributes(link, "Controller").Any());
    }

    private static IEnumerable<Route> Actions(ClassDeclarationSyntax type, ILookup<string, ClassDeclarationSyntax> classes, Func<SyntaxNode, string> where, List<string> unreadable)
    {
        var chain = Chain(type, classes).ToList();
        var controller = type.Identifier.ValueText is var typeName && typeName.EndsWith("Controller", StringComparison.Ordinal) ? typeName[..^"Controller".Length] : typeName;
        var area = chain.SelectMany(link => Attributes(link, "Area")).Select(FirstArgument).FirstOrDefault(name => name is not null);
        // The nearest class that has a route says where its actions live.
        var routed = chain.Select(link => Attributes(link, "Route").ToList()).FirstOrDefault(found => found.Count > 0) ?? [];
        var classRoutes = routed.Select(FirstArgument).ToList();
        if (classRoutes.Contains(null))
        {
            unreadable.Add(where(type));
            yield break;
        }

        // An override (OnActionExecuting) and Dispose are the framework's to call, not a request's.
        foreach (var method in type.Members.OfType<MethodDeclarationSyntax>().Where(method => method.Modifiers.Any(SyntaxKind.PublicKeyword)
            && !method.Modifiers.Any(SyntaxKind.StaticKeyword) && !method.Modifiers.Any(SyntaxKind.OverrideKeyword) && method.Identifier.ValueText != "Dispose"
            && !Attributes(method, "NonAction").Any() && method.TypeParameterList is null))
        {
            var action = Attributes(method, "ActionName").Select(FirstArgument).FirstOrDefault()
                ?? (method.Identifier.ValueText is var name && name.EndsWith("Async", StringComparison.Ordinal) && name.Length > 5 ? name[..^5] : name);
            // Each entry: a method and the template written with it, if any.
            var entries = new List<(string? Verb, string? Template)>();
            var unread = false;
            foreach (var attribute in method.AttributeLists.SelectMany(list => list.Attributes))
            {
                var literal = FirstArgument(attribute);
                var hasArgument = attribute.ArgumentList?.Arguments.Any(argument => argument.NameEquals is null) == true;
                if (VerbAttributes.TryGetValue(AttributeName(attribute), out var verb))
                {
                    unread |= hasArgument && literal is null;
                    entries.Add((verb, hasArgument ? literal : null));
                }
                else if (AttributeName(attribute) == "AcceptVerbs")
                {
                    entries.AddRange(attribute.ArgumentList?.Arguments.Where(argument => argument.NameEquals is null).Select(argument => Literal(argument.Expression)).OfType<string>()
                        .Select(each => ((string?)each.ToUpperInvariant(), (string?)null)) ?? []);
                }
            }

            var methodRoutes = Attributes(method, "Route").Select(FirstArgument).ToList();
            if (unread || methodRoutes.Contains(null))
            {
                unreadable.Add(where(method));
                continue;
            }

            if (entries.Count == 0)
            {
                entries.Add((null, null));
            }

            if (classRoutes.Count == 0 && methodRoutes.Count == 0 && entries.All(entry => entry.Template is null))
            {
                // No route attribute anywhere: the default route of MVC, {controller=Home}/{action=Index}/{id?}.
                var home = Join("", area ?? "");
                var folder = Join(home, controller);
                string[] patterns = [Join(folder, action + "/{id?}"), .. action == "Index" ? new[] { folder } : [], .. action == "Index" && controller == "Home" ? new[] { home } : []];
                foreach (var verb in entries.Select(entry => entry.Verb).Distinct())
                {
                    yield return new Route(verb, patterns, where(method), Conventional: true);
                }

                continue;
            }

            foreach (var (verb, template) in entries)
            {
                foreach (var own in template is not null ? [template] : methodRoutes.Count > 0 ? methodRoutes : [""])
                {
                    // A template that starts at the root leaves the controller's own route out.
                    var patterns = own!.StartsWith('/') || own.StartsWith("~/", StringComparison.Ordinal) || classRoutes.Count == 0
                        ? new[] { Join("", own.TrimStart('~')) }
                        : classRoutes.Select(prefix => Join(Join("", prefix!.TrimStart('~')), own)).ToArray();
                    foreach (var pattern in patterns)
                    {
                        yield return new Route(verb, [Token().Replace(pattern, match => match.Groups[1].Value.ToLowerInvariant() switch
                        {
                            "controller" => controller,
                            "action" => action,
                            _ => area ?? match.Value,
                        })], where(method));
                    }
                }
            }
        }
    }

    // What comes before the pattern of a Map* call: the groups it was added to, as far as the source shows them.
    private static (string Prefix, bool Any) Prefix(ExpressionSyntax target, int depth)
    {
        if (depth > 20)
        {
            return ("", true);
        }

        switch (target)
        {
            case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call:
                var (before, any) = Prefix(access.Expression, depth + 1);
                if (access.Name.Identifier.ValueText != "MapGroup")
                {
                    // A helper named like a route call (MapApiGroup) may add a group of its own.
                    return (before, any || access.Name.Identifier.ValueText.StartsWith("Map", StringComparison.Ordinal));
                }

                return call.ArgumentList.Arguments.Count > 0 && Literal(call.ArgumentList.Arguments[0].Expression) is { } group
                    ? (Join(before, group), any)
                    : ("", true);
            case ParenthesizedExpressionSyntax inner:
                return Prefix(inner.Expression, depth + 1);
            case AwaitExpressionSyntax awaited:
                return Prefix(awaited.Expression, depth + 1);
            case CastExpressionSyntax cast:
                return Prefix(cast.Expression, depth + 1);
            case IdentifierNameSyntax name:
                foreach (var scope in name.Ancestors())
                {
                    var parameter = scope switch
                    {
                        BaseMethodDeclarationSyntax method => method.ParameterList.Parameters.FirstOrDefault(each => each.Identifier.ValueText == name.Identifier.ValueText),
                        LocalFunctionStatementSyntax local => local.ParameterList.Parameters.FirstOrDefault(each => each.Identifier.ValueText == name.Identifier.ValueText),
                        ParenthesizedLambdaExpressionSyntax lambda => lambda.ParameterList.Parameters.FirstOrDefault(each => each.Identifier.ValueText == name.Identifier.ValueText),
                        SimpleLambdaExpressionSyntax lambda when lambda.Parameter.Identifier.ValueText == name.Identifier.ValueText => lambda.Parameter,
                        _ => null,
                    };
                    if (parameter is not null)
                    {
                        // The app itself has no prefix, nor has the builder UseEndpoints hands out; any other builder
                        // may be a group made elsewhere.
                        var root = parameter.Type?.ToString().TrimEnd('?').Split('.')[^1] == "WebApplication"
                            || scope.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "UseEndpoints" } } };
                        return ("", !root);
                    }

                    if (scope is BlockSyntax or CompilationUnitSyntax)
                    {
                        var declared = scope.DescendantNodes(node => node == scope || node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax) || node.Contains(name))
                            .OfType<VariableDeclaratorSyntax>()
                            .LastOrDefault(variable => variable.Identifier.ValueText == name.Identifier.ValueText && variable.SpanStart < name.SpanStart && variable.Initializer is not null);
                        if (declared is not null)
                        {
                            return Prefix(declared.Initializer!.Value, depth + 1);
                        }
                    }
                }

                // Not declared here: a type (WebApplication.CreateBuilder) has no prefix; a field or a loop variable
                // may hold a group.
                return ("", !char.IsUpper(name.Identifier.ValueText[0]));
            default:
                return ("", true);
        }
    }

    private static IEnumerable<Route> RazorPage(string repo, string path)
    {
        var text = File.ReadAllText(Path.Combine(repo, path));
        var parts = path.Split('/');
        var pages = Array.FindLastIndex(parts, part => part.Equals("Pages", StringComparison.OrdinalIgnoreCase));
        if (PageDirective().Match(text) is not { Success: true } directive || pages < 0 || pages == parts.Length - 1)
        {
            yield break;
        }

        var area = pages >= 2 && parts[pages - 2].Equals("Areas", StringComparison.OrdinalIgnoreCase) ? parts[pages - 1] : "";
        var page = string.Join('/', parts[(pages + 1)..])[..^".cshtml".Length];
        var folder = page.EndsWith("/Index", StringComparison.OrdinalIgnoreCase) ? page[..^"/Index".Length] : page.Equals("Index", StringComparison.OrdinalIgnoreCase) ? "" : null;
        string[] patterns = folder is null ? [Join(area, page)] : [Join(area, folder), Join(area, page)];
        var template = directive.Groups[1].Value;
        patterns = template.StartsWith('/') || template.StartsWith("~/", StringComparison.Ordinal)
            ? [Join("", template.TrimStart('~'))]
            : [.. patterns.Select(pattern => Join(pattern, template))];

        // The handlers are in the page itself or in the file beside it.
        var code = text + (File.Exists(Path.Combine(repo, path + ".cs")) ? File.ReadAllText(Path.Combine(repo, path + ".cs")) : "");
        var handlers = PageHandler().Matches(code).Select(match => (Verb: match.Groups[1].Value.ToUpperInvariant(), Name: match.Groups[2].Value)).Distinct().ToList();
        // A page is shown on GET whether or not it has a handler for it.
        foreach (var (verb, name) in handlers.Append(("GET", "")).Distinct())
        {
            yield return new Route(verb, patterns, path, Handler: name.Length > 0 ? name : null);
        }
    }

    private static string? FirstArgument(AttributeSyntax attribute) =>
        attribute.ArgumentList?.Arguments.FirstOrDefault(argument => argument.NameEquals is null) is { } argument ? Literal(argument.Expression) : "";

    private static string? Literal(SyntaxNode node) =>
        node is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression) ? literal.Token.ValueText : null;

    private static string Join(string prefix, string pattern) =>
        "/" + string.Join('/', new[] { prefix.Trim('/'), pattern.Trim('/') }.Where(part => part.Length > 0));

    [GeneratedRegex(@"\[(controller|action|area)\]", RegexOptions.IgnoreCase)]
    private static partial Regex Token();

    [GeneratedRegex(@"^[ \t]*@page\b[ \t]*(?:""([^""]*)"")?", RegexOptions.Multiline)]
    private static partial Regex PageDirective();

    [GeneratedRegex(@"^[ \t]*@page[ \t]+""([^""]+)""", RegexOptions.Multiline)]
    private static partial Regex ComponentPage();

    [GeneratedRegex(@"\bOn(Get|Post|Put|Delete|Patch|Head)(\w*?)(?:Async)?\s*\(")]
    private static partial Regex PageHandler();
}
