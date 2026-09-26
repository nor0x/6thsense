using System.Text;
using SixthSense.Core.Ingest;

namespace SixthSense.Core.Tests;

public class DocumentImporterTests
{
    private static Task<ImportedDocument> ImportText(string fileName, string text) =>
        DocumentImporter.ImportAsync(fileName, new MemoryStream(Encoding.UTF8.GetBytes(text)));

    private static async Task<ImportedDocument> ImportFixture(string fileName)
    {
        await using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", fileName));
        return await DocumentImporter.ImportAsync(fileName, file);
    }

    [Fact]
    public async Task Markdown_is_kept_and_first_h1_becomes_title()
    {
        var doc = await ImportText("notes.md", "Intro line\r\n\r\n# Garden Plans\r\n\r\nSome text.\r\n");
        Assert.Equal("Garden Plans", doc.Title);
        Assert.Equal("Intro line\n\n# Garden Plans\n\nSome text.\n", doc.Markdown);
    }

    [Fact]
    public async Task Text_without_heading_uses_file_name()
    {
        var doc = await ImportText("shopping list.txt", "milk\neggs");
        Assert.Equal("shopping list", doc.Title);
        Assert.Equal("milk\neggs\n", doc.Markdown);
    }

    [Fact]
    public async Task Code_is_fenced_and_comments_are_not_titles()
    {
        var doc = await ImportText("deploy.py", "# not a heading\nprint('hi')\n");
        Assert.Equal("deploy", doc.Title);
        Assert.Equal("```python\n# not a heading\nprint('hi')\n```\n", doc.Markdown);
    }

    [Fact]
    public async Task Unsupported_extension_throws()
    {
        Assert.False(DocumentImporter.IsSupported("movie.mp4"));
        await Assert.ThrowsAsync<NotSupportedException>(() => ImportText("movie.mp4", "x"));
    }

    [Theory]
    [InlineData("sample.pdf", "Photosynthesis converts light into chemical energy")]
    [InlineData("sample.docx", "## Watering")]
    [InlineData("sample.xlsx", "| Seeds | 12 |")]
    [InlineData("sample.pptx", "beekeeping pilot")]
    public async Task Documents_are_converted_to_markdown(string fileName, string expected)
    {
        Assert.True(DocumentImporter.IsSupported(fileName));
        var doc = await ImportFixture(fileName);
        Assert.Contains(expected, doc.Markdown);
    }

    [Fact]
    public async Task Docx_heading_becomes_title()
    {
        var doc = await ImportFixture("sample.docx");
        Assert.Equal("Quarterly Garden Plan", doc.Title);
    }

    [Fact]
    public async Task Corrupt_document_throws()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => ImportText("broken.pdf", "not a pdf"));
    }
}
