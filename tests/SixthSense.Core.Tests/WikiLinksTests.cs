using SixthSense.Core.Ingest;

namespace SixthSense.Core.Tests;

public class WikiLinksTests
{
    [Fact]
    public void Parses_plain_alias_and_heading_links()
    {
        var links = WikiLinks.Parse("See [[Alpha]], [[Beta|the beta]] and [[Gamma#Intro]]. Again [[alpha]].");
        Assert.Equal(["Alpha", "Beta", "Gamma"], links);
    }

    [Fact]
    public void Ignores_links_in_code()
    {
        var links = WikiLinks.Parse("`[[NotALink]]`\n```\n[[AlsoNot]]\n```\n[[Real]]");
        Assert.Equal(["Real"], links);
    }
}
