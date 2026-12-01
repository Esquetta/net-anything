using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;

namespace NetAnything;

/// <summary>
/// Differences a config may tell the comparison to ignore, for a change that moves the app to another web stack.
/// Each one can hide a real change, so none is on by default, all are locked with the recording, and every gate lists them.
/// </summary>
/// <param name="IgnoreHeaders">Response headers that are not compared at all.</param>
/// <param name="ServerPages">"status-only": an error page the web server itself made is compared by status code only.</param>
/// <param name="Html">"structure": HTML is compared as parsed, not as written.</param>
public sealed record CompareOptions(string[]? IgnoreHeaders = null, string? ServerPages = null, string? Html = null)
{
    // Without these the comparison of redirects and cookies would mean nothing.
    private static readonly string[] HeadersThatCannotBeIgnored = ["location", "set-cookie"];

    public bool StatusOnlyServerPages => ServerPages == "status-only";

    public bool HtmlByStructure => Html == "structure";

    public void Validate()
    {
        if (ServerPages is not (null or "status-only"))
        {
            throw new ToolException($"compare.serverPages can only be \"status-only\", not \"{ServerPages}\".");
        }

        if (Html is not (null or "structure"))
        {
            throw new ToolException($"compare.html can only be \"structure\", not \"{Html}\".");
        }

        if ((IgnoreHeaders ?? []).FirstOrDefault(header => HeadersThatCannotBeIgnored.Contains(header.ToLowerInvariant())) is { } header)
        {
            throw new ToolException($"compare.ignoreHeaders cannot contain {header}: where a redirect goes and which cookies are set is always compared.");
        }
    }

    /// <summary>One line per thing this config switches off, for the output of record and gate.</summary>
    public IEnumerable<string> Describe()
    {
        foreach (var header in IgnoreHeaders ?? [])
        {
            yield return $"the header {header.ToLowerInvariant()}";
        }

        if (StatusOnlyServerPages)
        {
            yield return "the body of an error page the server made, or of an error with no body (status code only)";
        }

        if (HtmlByStructure)
        {
            yield return "how HTML is written (indentation, attribute order, class order, character references)";
        }
    }
}

/// <summary>What two web stacks write differently although the behaviour is the same.</summary>
public static partial class CrossStack
{
    private static readonly string[] WhitespaceKept = ["pre", "textarea", "script", "style"];

    /// <summary>
    /// A cookie with its attributes in one spelling: names in lower case, in alphabetical order.
    /// Name, value and attribute values stay as they are (the SameSite value, which browsers read without
    /// regard to case, is lower-cased); a client cannot tell the spellings apart.
    /// </summary>
    public static string Cookie(string cookie)
    {
        var parts = cookie.Split(';');
        var attributes = parts.Skip(1).Select(part => part.Trim()).Where(part => part.Length > 0).Select(part =>
        {
            var equals = part.IndexOf('=');
            if (equals < 0)
            {
                return part.ToLowerInvariant();
            }

            var name = part[..equals].ToLowerInvariant();
            var value = part[(equals + 1)..];
            return $"{name}={(name == "samesite" ? value.ToLowerInvariant() : value)}";
        });
        return string.Join("; ", [parts[0].Trim(), .. attributes.Order(StringComparer.Ordinal)]);
    }

    /// <summary>
    /// True when an error response carries no page of the app's own: no body at all, or, in a recording, an error
    /// page IIS or ASP.NET generated. In the run being judged only an empty body counts, so that a page which merely
    /// looks like the server's cannot stand in for the recorded one.
    /// </summary>
    public static bool IsServerMade(string? body, bool current) =>
        string.IsNullOrWhiteSpace(body) || (!current && ServerPage().IsMatch(body));

    /// <summary>
    /// HTML as a list of nodes: one line per tag, comment and piece of text. Attributes are in alphabetical order,
    /// class names sorted, character references resolved; line breaks and indentation between nodes are dropped and
    /// runs of spaces inside text collapsed. Element order, attribute values, comments and text are kept; a space
    /// between two nodes on one line is kept, because it shows on the page.
    /// </summary>
    public static IEnumerable<string> HtmlStructure(string html)
    {
        var lines = new List<string>();
        var parser = new HtmlParser();
        if (WholeDocument().IsMatch(html))
        {
            var document = parser.ParseDocument(html);
            if (document.Doctype is { } doctype)
            {
                lines.Add($"<!doctype {doctype.Name}>");
            }

            foreach (var node in document.ChildNodes.Where(node => node is not IDocumentType))
            {
                Walk(node, keepWhitespace: false, lines);
            }
        }
        else
        {
            // A fragment is parsed as the contents of a template: there, table rows and cells keep their tags,
            // which the parser would throw away if it met them directly inside a body.
            var template = (IHtmlTemplateElement)parser.ParseDocument($"<template>{html}</template>").QuerySelector("template")!;
            foreach (var node in template.Content.ChildNodes)
            {
                Walk(node, keepWhitespace: false, lines);
            }
        }

        return lines;
    }

    private static void Walk(INode node, bool keepWhitespace, List<string> lines)
    {
        switch (node)
        {
            case IElement element:
                var attributes = element.Attributes.OrderBy(attribute => attribute.Name, StringComparer.Ordinal).Select(attribute =>
                    $" {attribute.Name}=\"{Escape(attribute.Name == "class" ? string.Join(' ', attribute.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal)) : attribute.Value).Replace("\"", "&quot;")}\"");
                lines.Add($"<{element.LocalName}{string.Concat(attributes)}>");
                // The children of a template live in its content, not among its child nodes.
                foreach (var child in element is IHtmlTemplateElement template ? template.Content.ChildNodes : element.ChildNodes)
                {
                    Walk(child, keepWhitespace || WhitespaceKept.Contains(element.LocalName), lines);
                }

                lines.Add($"</{element.LocalName}>");
                break;
            case IComment comment:
                // Comments can carry behaviour (conditional comments, binding syntax of script libraries).
                lines.Add($"<!--{Escape(comment.Data.Trim())}-->");
                break;
            case IText text when keepWhitespace:
                lines.Add(Escape(text.Data).ReplaceLineEndings("\\n"));
                break;
            case IText text:
                // Only spaces, tabs and line breaks are white space here; a non-breaking space is content.
                var collapsed = Spaces().Replace(LayoutAtEdge().Replace(text.Data, ""), " ");
                if (collapsed.Length > 0)
                {
                    lines.Add(Escape(collapsed));
                }

                break;
        }
    }

    // Text and attribute values are written so that they cannot be mistaken for a tag or for another attribute.
    private static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    [GeneratedRegex(@"<title>IIS [\d.]+ Detailed Error|<h1>\s*Server Error in '[^']*' Application\.", RegexOptions.IgnoreCase)]
    private static partial Regex ServerPage();

    [GeneratedRegex(@"<!doctype|<html[\s>]", RegexOptions.IgnoreCase)]
    private static partial Regex WholeDocument();

    // White space at the start or end of a piece of text that contains a line break is layout of the source file.
    [GeneratedRegex(@"^[ \t\f]*[\r\n][ \t\r\n\f]*|[ \t\f]*[\r\n][ \t\r\n\f]*$")]
    private static partial Regex LayoutAtEdge();

    [GeneratedRegex(@"[ \t\r\n\f]+")]
    private static partial Regex Spaces();
}
