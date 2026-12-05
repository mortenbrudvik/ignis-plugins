using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.AutoIdentifiers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace PluginGuidePage;

/// <summary>What <see cref="GuidePage.Render"/> makes of the guide: the table of contents and the body, both HTML.</summary>
/// <param name="Contents">An <c>&lt;ol&gt;</c> of links to the guide's <c>##</c> headings.</param>
/// <param name="Body">The guide from its first <c>##</c> heading on.</param>
public sealed record GuideHtml(string Contents, string Body);

/// <summary>The guide or the page cannot be used as they are. The message lists every problem, one per line.</summary>
public sealed class GuidePageException(string message) : Exception(message);

/// <summary>
/// Turns the plugin guide (a Markdown file in this repo) into the two regions of the plugin page on the
/// homepage, which is hand-written HTML. The page is public, so a link that only works inside this repo's checkout
/// (<c>other-page.md</c>, <c>../../Src/A.cs</c>) would be broken for readers and would give the repo's layout away,
/// and so would a link into one of the owner's other GitHub repositories, which may be private.
/// </summary>
public static class GuidePage
{
    private const string ContentsMarker = "guide:contents";
    private const string BodyMarker = "guide:body";

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseAutoIdentifiers(AutoIdentifierOptions.GitHub)
        .UseEmphasisExtras()
        .DisableHtml()
        .Build();

    /// <summary>
    /// Renders the guide. The page has its own title and lede, so everything before the first <c>##</c> heading
    /// (the <c>#</c> title and the introduction) is left out, and only what is left is checked for links: every
    /// link must be <c>https://</c>, <c>http://</c>, <c>mailto:</c> or an <c>#anchor</c> that a heading has, and none
    /// may point into the owner's GitHub account (<c>github.com/mortenbrudvik/</c>) except at this repository,
    /// <c>ignis-plugins</c>.
    /// </summary>
    /// <exception cref="GuidePageException">The guide has no <c>##</c> section, or a link that is not allowed.</exception>
    public static GuideHtml Render(string markdown)
    {
        var document = Markdown.Parse(markdown, Pipeline);

        var firstSection = document.ToList().FindIndex(b => b is HeadingBlock { Level: 2 });
        if (firstSection < 0)
            throw new GuidePageException("The guide has no ## heading, so there is nothing to put on the page.");
        for (var i = 0; i < firstSection; i++)
            document.RemoveAt(0);

        CheckLinks(document);

        // The ids come from the same parse that renders the headings, so a link in the contents cannot miss its heading.
        var contents = new StringBuilder("<ol>\n");
        foreach (var heading in document.OfType<HeadingBlock>().Where(h => h.Level == 2))
            contents.Append("<li><a href=\"#").Append(WebUtility.HtmlEncode(IdOf(heading))).Append("\">")
                .Append(WebUtility.HtmlEncode(PlainText(heading))).Append("</a></li>\n");
        contents.Append("</ol>\n");

        return new GuideHtml(contents.ToString(), document.ToHtml(Pipeline).ReplaceLineEndings("\n"));
    }

    /// <summary>
    /// Puts the guide into the page: what is between <c>&lt;!-- guide:contents --&gt;</c> and
    /// <c>&lt;!-- /guide:contents --&gt;</c>, and between the same pair for <c>guide:body</c>, is replaced. The markers stay.
    /// </summary>
    /// <exception cref="GuidePageException">A marker pair is missing, doubled or the wrong way round.</exception>
    public static string Apply(string page, GuideHtml guide)
    {
        var problems = new List<string>();
        CheckMarkers(page, ContentsMarker, problems);
        CheckMarkers(page, BodyMarker, problems);
        if (problems.Count > 0)
            throw new GuidePageException(string.Join('\n', problems));

        return Fill(Fill(page, ContentsMarker, guide.Contents), BodyMarker, guide.Body);
    }

    /// <summary>Sets the <c>&lt;lastmod&gt;</c> of <paramref name="url"/> in a sitemap to <paramref name="day"/> (<c>yyyy-MM-dd</c>).</summary>
    /// <exception cref="GuidePageException">The sitemap does not list the URL.</exception>
    public static string TouchSitemap(string sitemap, string url, DateOnly day)
    {
        var found = false;
        var result = UrlElement.Replace(sitemap, match =>
        {
            var loc = Loc.Match(match.Value);
            if (!loc.Success || loc.Groups[1].Value.Trim() != url)
                return match.Value;

            found = true;
            var lastmod = $"<lastmod>{day:yyyy-MM-dd}</lastmod>";
            if (Lastmod.IsMatch(match.Value))
                return Lastmod.Replace(match.Value, lastmod);

            // No lastmod yet: add one under the loc, indented like it.
            var indent = Regex.Match(match.Value[..loc.Index], @"\r?\n[ \t]*$");
            return match.Value.Insert(loc.Index + loc.Length, indent.Success ? indent.Value + lastmod : lastmod);
        });

        return found ? result : throw new GuidePageException($"The sitemap does not list {url}.");
    }

    private static readonly Regex UrlElement = new(@"<url>.*?</url>", RegexOptions.Singleline);
    private static readonly Regex Loc = new(@"<loc>(.*?)</loc>", RegexOptions.Singleline);
    private static readonly Regex Lastmod = new(@"<lastmod>[^<]*</lastmod>");

    private static string IdOf(HeadingBlock heading) => heading.GetAttributes().Id ?? "";

    private static void CheckLinks(MarkdownDocument document)
    {
        var anchors = document.Descendants<HeadingBlock>().Select(IdOf).ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();

        // LinkInline covers inline, reference-style and image links; the parser has resolved the references already.
        foreach (var link in document.Descendants<LinkInline>())
            CheckTarget(link.Url, link.Line, anchors, problems);
        foreach (var autolink in document.Descendants<AutolinkInline>())
            CheckTarget(autolink.Url, autolink.Line, anchors, problems);

        if (problems.Count > 0)
            throw new GuidePageException(string.Join('\n', problems));
    }

    private static void CheckTarget(string? target, int line, HashSet<string> anchors, List<string> problems)
    {
        var where = line >= 0 ? $"line {line + 1}: " : "";
        target ??= "";

        if (target.StartsWith('#'))
        {
            if (!anchors.Contains(Uri.UnescapeDataString(target[1..])))
                problems.Add($"{where}\"{target}\" is not the anchor of any heading on the page");
        }
        else if (!AllowedScheme.IsMatch(target))
        {
            problems.Add($"{where}\"{target}\" is not an https://, http://, mailto: or #anchor link (a file in the repo is not on the page)");
        }
        else if (OwnersOtherRepositories.IsMatch(target))
        {
            problems.Add($"{where}\"{target}\" points into one of the owner's other repositories on GitHub, which readers of the page can't open");
        }
    }

    private static readonly Regex AllowedScheme = new(@"^(https?://|mailto:)\S", RegexOptions.IgnoreCase);

    /// <summary>
    /// The owner's GitHub account, except the public repositories <c>ignis-plugins</c> (the SDK) and
    /// <c>ignis-plugin-registry</c> (the plugin list): the other repositories there may be private, and a link to one is
    /// broken for every reader. The lookahead spares a public repository only when the next character is <c>/</c>,
    /// <c>?</c>, <c>#</c> or the end, so <c>ignis-pluginsx</c> is still refused.
    /// </summary>
    private static readonly Regex OwnersOtherRepositories = new(
        @"^https?://(www\.)?github\.com/mortenbrudvik(?!/(ignis-plugins|ignis-plugin-registry)([/?#]|$))(/|$)", RegexOptions.IgnoreCase);

    private static string PlainText(HeadingBlock heading)
    {
        var text = new StringBuilder();
        foreach (var inline in heading.Inline?.Descendants() ?? [])
        {
            switch (inline)
            {
                case LiteralInline literal: text.Append(literal.Content.ToString()); break;
                case CodeInline code: text.Append(code.Content); break;
                case LineBreakInline: text.Append(' '); break;
            }
        }
        return text.ToString();
    }

    private static string Open(string marker) => $"<!-- {marker} -->";

    private static string Close(string marker) => $"<!-- /{marker} -->";

    private static void CheckMarkers(string page, string marker, List<string> problems)
    {
        var open = Occurrences(page, Open(marker));
        var close = Occurrences(page, Close(marker));
        if (open != 1 || close != 1)
            problems.Add($"The page needs {Open(marker)} and {Close(marker)} exactly once each (it has {open} and {close}).");
        else if (page.IndexOf(Close(marker), StringComparison.Ordinal) < page.IndexOf(Open(marker), StringComparison.Ordinal))
            problems.Add($"{Close(marker)} comes before {Open(marker)} on the page.");
    }

    private static int Occurrences(string text, string value)
    {
        var count = 0;
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static string Fill(string page, string marker, string html)
    {
        var openEnd = page.IndexOf(Open(marker), StringComparison.Ordinal) + Open(marker).Length;
        var closeStart = page.IndexOf(Close(marker), StringComparison.Ordinal);
        return page[..openEnd] + "\n" + html.TrimEnd('\n') + "\n" + page[closeStart..];
    }
}
