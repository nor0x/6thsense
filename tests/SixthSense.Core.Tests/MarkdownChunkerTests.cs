using SixthSense.Core.Ingest;

namespace SixthSense.Core.Tests;

public class MarkdownChunkerTests
{
    [Fact]
    public void Splits_by_headings_and_tracks_heading_path()
    {
        var chunker = new MarkdownChunker { TargetChars = 40, MaxChars = 200 };
        var md = "Intro text here.\n\n# Setup\nInstall things carefully.\n\n## Linux\nUse apt to install packages.\n\n# Usage\nRun it.";
        var chunks = chunker.Chunk("Guide", md);

        Assert.Contains(chunks, c => c.HeadingPath == "Guide" && c.Text.Contains("Intro"));
        Assert.Contains(chunks, c => c.HeadingPath == "Guide > Setup > Linux" && c.Text.Contains("apt"));
        Assert.Contains(chunks, c => c.HeadingPath == "Guide > Usage" && c.Text.Contains("Run it"));
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.Index));
    }

    [Fact]
    public void Splits_long_sections_with_overlap()
    {
        var chunker = new MarkdownChunker { TargetChars = 100, MaxChars = 150, OverlapChars = 20 };
        var md = string.Join("\n\n", Enumerable.Range(0, 10).Select(i => $"Paragraph {i} " + new string('x', 40)));
        var chunks = chunker.Chunk("Long", md);
        Assert.True(chunks.Count > 3);
        Assert.All(chunks, c => Assert.True(c.Text.Length <= 150 + 20));
    }

    [Fact]
    public void Empty_markdown_has_no_chunks() => Assert.Empty(new MarkdownChunker().Chunk("T", "  "));
}
