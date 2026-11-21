using System.Text;
using PluginGuidePage;

// Fills the plugin guide page on the homepage from the guide in this repo and bumps the page's <lastmod> in the
// homepage's sitemap. Both files are written in place, as UTF-8 without BOM with \n line ends, like the homepage's
// own files. Nothing is written when the guide is refused.
//
//   dotnet run --project tools/PluginGuidePage -- --guide docs/developer-guide.md --page <plugins.html> --sitemap <sitemap.xml>

const string PageUrl = "https://brudvik.com/ignis/plugins";

string? guidePath = null, pagePath = null, sitemapPath = null;
for (var i = 0; i < args.Length; i++)
{
    var next = i + 1 < args.Length ? args[i + 1] : null;
    switch (args[i])
    {
        case "--guide" when next is not null: guidePath = next; i++; break;
        case "--page" when next is not null: pagePath = next; i++; break;
        case "--sitemap" when next is not null: sitemapPath = next; i++; break;
        default:
            Console.Error.WriteLine($"Unexpected argument: {args[i]}");
            return Usage();
    }
}

if (guidePath is null || pagePath is null || sitemapPath is null)
    return Usage();

try
{
    var today = DateOnly.FromDateTime(DateTime.Now);
    var page = ReadText(pagePath);
    var sitemap = ReadText(sitemapPath);

    var guide = GuidePage.Render(File.ReadAllText(guidePath));
    var newPage = GuidePage.Apply(page, guide);
    var newSitemap = GuidePage.TouchSitemap(sitemap, PageUrl, today);

    WriteText(pagePath, newPage);
    WriteText(sitemapPath, newSitemap);

    Console.WriteLine($"{pagePath}: {(newPage == page ? "unchanged" : "updated")} ({guide.Contents.Split("<li>").Length - 1} sections)");
    Console.WriteLine($"{sitemapPath}: {(newSitemap == sitemap ? "unchanged" : $"{PageUrl} lastmod set to {today:yyyy-MM-dd}")}");
    return 0;
}
catch (GuidePageException ex)
{
    Console.Error.WriteLine("Nothing was written:");
    Console.Error.WriteLine(ex.Message);
    return 1;
}
catch (IOException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static int Usage()
{
    Console.Error.WriteLine("Usage: PluginGuidePage --guide <markdown> --page <html> --sitemap <xml>");
    return 2;
}

static string ReadText(string path) => File.ReadAllText(path).ReplaceLineEndings("\n");

static void WriteText(string path, string text) => File.WriteAllText(path, text, new UTF8Encoding(false));
