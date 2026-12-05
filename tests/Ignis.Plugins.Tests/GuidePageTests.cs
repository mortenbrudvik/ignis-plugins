using PluginGuidePage;
using Shouldly;

namespace Ignis.Plugins.Tests;

/// <summary>
/// tools/PluginGuidePage: fills the plugin guide page on the homepage from the guide in this repo. The page is
/// public, so a guide that links into the owner's other repositories on GitHub, or to an anchor nobody has, must be refused.
/// </summary>
public class GuidePageTests
{
    private const string Url = "https://brudvik.com/ignis/plugins";

    [Fact]
    public void Render_MakesContentsFromTheTopHeadings()
    {
        var guide = GuidePage.Render("# T\n\nIntro\n\n## A\n\ntext\n\n### Deeper\n\n## B b\n");

        guide.Contents.ShouldStartWith("<ol>");
        guide.Contents.ShouldContain("href=\"#a\"");
        guide.Contents.ShouldContain("href=\"#b-b\"");
        guide.Contents.ShouldNotContain("#deeper");
        guide.Contents.IndexOf("#a\"", StringComparison.Ordinal).ShouldBeLessThan(guide.Contents.IndexOf("#b-b\"", StringComparison.Ordinal));
        guide.Body.ShouldNotContain("Intro");
        guide.Body.ShouldNotContain("<h1");
        guide.Body.ShouldContain("<h2 id=\"a\">A</h2>");
        guide.Body.ShouldContain("<h2 id=\"b-b\">B b</h2>");
    }

    [Fact]
    public void Render_GivesTheContentsTheSameIdentifiersAsTheHeadings_EvenForRepeatedAndPunctuatedOnes()
    {
        var guide = GuidePage.Render("# T\n\n## Setup\n\n## Setup\n\n## What's `new`?\n");

        guide.Contents.ShouldContain("href=\"#setup\"");
        guide.Contents.ShouldContain("href=\"#setup-1\"");
        guide.Body.ShouldContain("<h2 id=\"setup-1\">");
        guide.Contents.ShouldContain("What&#39;s new?");
    }

    [Fact]
    public void Render_KeepsTables_AndShowsRawHtmlAsText()
    {
        var guide = GuidePage.Render("# T\n\n## A\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n<script>x</script>\n");

        guide.Body.ShouldContain("<table>");
        guide.Body.ShouldNotContain("<script>");
        guide.Body.ShouldContain("&lt;script&gt;");
    }

    [Fact]
    public void Render_KeepsCodeFences_AndExternalLinks()
    {
        var guide = GuidePage.Render("# T\n\n## A\n\n```csharp\nvar x = 1;\n```\n\n[docs](https://example.com/a), [mail](mailto:a@b.c), [old](http://example.com).\n");

        guide.Body.ShouldContain("<pre><code class=\"language-csharp\">");
        guide.Body.ShouldContain("href=\"https://example.com/a\"");
    }

    [Fact]
    public void Render_RefusesALinkToARepoFile()
    {
        var ex = Should.Throw<GuidePageException>(() =>
            GuidePage.Render("# T\n\n## A\n\nSee [x](other-page.md) and [y](../../Src/A.cs).\n"));

        ex.Message.ShouldContain("other-page.md");
        ex.Message.ShouldContain("../../Src/A.cs");
    }

    [Fact]
    public void Render_RefusesBadLinksOfEveryKind_OnePerLine()
    {
        const string guide = "# T\n\n## A\n\n![img](images/a.png) <ftp://example.org/x> [ref][r] [ok](https://example.com)\n\n[r]: ../README.md\n";

        var ex = Should.Throw<GuidePageException>(() => GuidePage.Render(guide));

        ex.Message.ShouldContain("images/a.png");
        ex.Message.ShouldContain("../README.md");
        ex.Message.ShouldContain("ftp://example.org/x");
        ex.Message.ShouldNotContain("example.com");
        ex.Message.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length.ShouldBe(3);
    }

    [Theory]
    [InlineData("https://github.com/mortenbrudvik/Ignis/blob/main/README.md")]
    [InlineData("http://www.GitHub.com/MortenBrudvik/Ignis")]
    [InlineData("https://github.com/mortenbrudvik/")]
    [InlineData("https://github.com/mortenbrudvik/ignis-pluginsx")]
    [InlineData("https://github.com/mortenbrudvik/ignis-plugin-registryx")]
    [InlineData("https://github.com/mortenbrudvik/ignis")]
    public void Render_RefusesALinkIntoTheOwnersOtherRepositories(string url)
    {
        var ex = Should.Throw<GuidePageException>(() => GuidePage.Render($"# T\n\n## A\n\nSee [the code]({url}).\n"));

        ex.Message.ShouldBe($"line 5: \"{url}\" points into one of the owner's other repositories on GitHub, which readers of the page can't open");
    }

    [Theory]
    [InlineData("https://github.com/mortenbrudvik/ignis-plugins")]
    [InlineData("https://github.com/mortenbrudvik/ignis-plugins/")]
    [InlineData("https://github.com/MortenBrudvik/Ignis-Plugins/blob/main/docs/developer-guide.md")]
    [InlineData("https://github.com/mortenbrudvik/ignis-plugin-registry")]
    [InlineData("https://github.com/mortenbrudvik/ignis-plugin-registry/blob/main/CONTRIBUTING.md")]
    public void Render_AllowsALinkIntoThePublicRepositories(string url)
    {
        Should.NotThrow(() => GuidePage.Render($"# T\n\n## A\n\nSee [the SDK]({url}).\n"));
    }

    [Fact]
    public void Render_AllowsOtherGitHubLinks()
    {
        Should.NotThrow(() => GuidePage.Render("# T\n\n## A\n\n[x](https://github.com/dotnet/runtime) [y](https://github.com/mortenbrudvikson/x)\n"));
    }

    [Fact]
    public void Render_RefusesAnAnchorNoHeadingHas()
    {
        var ex = Should.Throw<GuidePageException>(() => GuidePage.Render("# T\n\n## A\n\n[x](#nowhere)\n"));
        ex.Message.ShouldContain("#nowhere");

        Should.NotThrow(() => GuidePage.Render("# T\n\n## A\n\n[x](#a)\n"));
    }

    [Fact]
    public void Apply_ReplacesOnlyBetweenTheMarkers()
    {
        const string page = "<html>\n<!-- guide:contents -->\nold\n<!-- /guide:contents -->\n<main>\n<!-- guide:body -->\nold body\n<!-- /guide:body -->\n</main>\n</html>\n";
        var guide = new GuideHtml("<ol>c</ol>\n", "<p>b</p>\n");

        var result = GuidePage.Apply(page, guide);

        result.ShouldBe("<html>\n<!-- guide:contents -->\n<ol>c</ol>\n<!-- /guide:contents -->\n<main>\n<!-- guide:body -->\n<p>b</p>\n<!-- /guide:body -->\n</main>\n</html>\n");
        GuidePage.Apply(result, guide).ShouldBe(result);
    }

    [Theory]
    [InlineData("<html></html>")]
    [InlineData("<!-- guide:contents --><!-- /guide:contents -->")]
    [InlineData("<!-- guide:contents --><!-- /guide:contents --><!-- guide:body --><!-- /guide:body --><!-- guide:body --><!-- /guide:body -->")]
    [InlineData("<!-- /guide:contents --><!-- guide:contents --><!-- guide:body --><!-- /guide:body -->")]
    public void Apply_RefusesAPageWithoutMarkers(string page)
    {
        Should.Throw<GuidePageException>(() => GuidePage.Apply(page, new GuideHtml("c", "b")));
    }

    [Fact]
    public void TouchSitemap_SetsTheDay()
    {
        const string sitemap = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<urlset>\n  <url>\n    <loc>https://brudvik.com/ignis</loc>\n    <lastmod>2026-01-01</lastmod>\n  </url>\n  <url>\n    <loc>https://brudvik.com/ignis/plugins</loc>\n    <lastmod>2026-02-02</lastmod>\n  </url>\n</urlset>\n";

        var result = GuidePage.TouchSitemap(sitemap, Url, new DateOnly(2026, 11, 18));

        result.ShouldBe(sitemap.Replace("2026-02-02", "2026-11-18"));
    }

    [Fact]
    public void TouchSitemap_AddsALastmodTheUrlLacks()
    {
        const string sitemap = "<urlset>\n  <url>\n    <loc>https://brudvik.com/ignis/plugins</loc>\n  </url>\n</urlset>\n";

        var result = GuidePage.TouchSitemap(sitemap, Url, new DateOnly(2026, 11, 18));

        result.ShouldBe("<urlset>\n  <url>\n    <loc>https://brudvik.com/ignis/plugins</loc>\n    <lastmod>2026-11-18</lastmod>\n  </url>\n</urlset>\n");
    }

    [Fact]
    public void TouchSitemap_RefusesAMissingUrl()
    {
        const string sitemap = "<urlset><url><loc>https://brudvik.com/ignis</loc><lastmod>2026-01-01</lastmod></url></urlset>";

        var ex = Should.Throw<GuidePageException>(() => GuidePage.TouchSitemap(sitemap, Url, new DateOnly(2026, 11, 18)));

        ex.Message.ShouldContain(Url);
    }
}
