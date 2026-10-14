using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SixthSense.Core.AI;
using SixthSense.Core.Ingest;
using SixthSense.Core.Model;
using SixthSense.Core.Storage;
using SixthSense.Core.Tests.Fakes;
using SixthSense.Core.Topics;

namespace SixthSense.Core.Tests;

public class VisualExtractionTests
{
    private const string Checklist = """{"title":"Hive inspection checklist","description":"A checklist for inspecting a beehive.","text":"1. Check the queen\n2. Count frames of brood","isDocumentPage":false}""";
    private const string ScannedPage = """{"title":"Hive inspection checklist","description":"A scanned page.","text":"Check the queen and count the frames of brood.","isDocumentPage":true}""";

    private static FakeChat Vision(string json) => new(prompt => prompt.Contains("from the file") ? json : """{"entities":[],"relations":[]}""");

    private static AiServices Ai(FakeChat? vision) => new(
        new FakeChat(_ => """{"entities":[],"relations":[]}"""), "fake-chat", new FakeEmbeddings(), "fake:embed",
        vision is null ? null : new ActivityChatClient(vision, "Fake:vision"), "Fake:vision");

    private static IngestPipeline Pipeline(AiServices ai) =>
        new(ai, new MarkdownChunker(), new PlacementService(ai, NullLogger<PlacementService>.Instance), NullLogger<IngestPipeline>.Instance);

    private static FileStream Fixture(string name) => File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static async Task<NoteNode> ImportAsync(TestStore t, string fixture, ImportOptions? options = null)
    {
        await using var file = Fixture(fixture);
        var r = await new FileImportService(new IngestQueue()).ImportAsync(t.Store, "u", fixture, file, options ?? new ImportOptions());
        Assert.Null(r.Error);
        return (await t.Store.GetSnapshotAsync()).Notes[r.NoteId!.Value];
    }

    private static async Task<NoteNode> NoteAsync(TestStore t, Guid id) => (await t.Store.GetSnapshotAsync()).Notes[id];

    [Fact]
    public async Task Images_are_imported_by_name_and_wait_for_a_vision_model()
    {
        await using var t = await TestStore.CreateAsync();
        var note = await ImportAsync(t, "sample.png");
        Assert.Equal("sample", note.Data.Title);
        Assert.Contains("PNG file `sample.png`", note.Data.Markdown);
        Assert.True(note.Data.ExtractionPending);
        Assert.True(note.Data.HasBlob);

        // Without a vision model the note is indexed by name and stays pending.
        Assert.True(await Pipeline(Ai(null)).ProcessNoteAsync(t.Store, note.Id, false, default));
        note = await NoteAsync(t, note.Id);
        Assert.True(note.Data.ExtractionPending);
        Assert.Null(note.Data.IngestError);
        Assert.Contains("PNG file", note.Data.Markdown);
    }

    [Fact]
    public async Task A_vision_model_describes_an_image_and_transcribes_its_text()
    {
        await using var t = await TestStore.CreateAsync();
        var note = await ImportAsync(t, "sample.png");
        var vision = Vision(Checklist);

        Assert.True(await Pipeline(Ai(vision)).ProcessNoteAsync(t.Store, note.Id, false, default));

        note = await NoteAsync(t, note.Id);
        Assert.Equal("Hive inspection checklist", note.Data.Title);
        Assert.StartsWith("# Hive inspection checklist\n\nA checklist for inspecting a beehive.\n\n## Text in image\n\n1. Check the queen", note.Data.Markdown);
        Assert.False(note.Data.ExtractionPending);
        Assert.Equal("vision:Fake:vision", note.Data.ExtractedBy);
        Assert.Single(note.Data.ImageDescriptions!);
        Assert.Contains(t.Store.SnapshotChunks(note.Id), c => c.Contains("Count frames of brood"));

        var image = Assert.Single(vision.Calls.SelectMany(c => c).SelectMany(m => m.Contents).OfType<DataContent>());
        Assert.Equal("image/png", image.MediaType);

        // Logged under "describe", with the image listed but never its bytes.
        var entry = Assert.Single(t.Store.Activity.Query(new ActivityQuery(Kind: ActivityKinds.Ai)).Items, e => e.Name == "chat:describe");
        Assert.Contains("image/png 7.8 KB", entry.ArgsJson);
        Assert.DoesNotContain("iVBOR", entry.ArgsJson);
        Assert.True(entry.ArgsJson!.Length < 2000);

        // Done: an unchanged note is not described again.
        Assert.False(await Pipeline(Ai(vision)).ProcessNoteAsync(t.Store, note.Id, false, default));
        Assert.Single(vision.Calls);
    }

    [Fact]
    public async Task Scanned_pages_become_their_text()
    {
        await using var t = await TestStore.CreateAsync();
        var note = await ImportAsync(t, "scanned.pdf");
        Assert.True(note.Data.ExtractionPending);
        Assert.Equal("scanned", note.Data.Title);

        await Pipeline(Ai(Vision(ScannedPage))).ProcessNoteAsync(t.Store, note.Id, false, default);

        note = await NoteAsync(t, note.Id);
        Assert.Equal("Hive inspection checklist", note.Data.Title);
        Assert.Equal("Check the queen and count the frames of brood.\n", note.Data.Markdown);
    }

    [Fact]
    public async Task Figures_in_documents_are_captioned_where_they_appear_and_described_only_once()
    {
        await using var t = await TestStore.CreateAsync();
        var note = await ImportAsync(t, "figure.docx");
        Assert.True(note.Data.ExtractionPending);
        Assert.Equal("Quarterly Garden Plan", note.Data.Title);
        Assert.DoesNotContain("image_0", note.Data.Markdown);
        Assert.Contains("Plant tomatoes", note.Data.Markdown);

        var vision = Vision(Checklist);
        await Pipeline(Ai(vision)).ProcessNoteAsync(t.Store, note.Id, false, default);

        note = await NoteAsync(t, note.Id);
        Assert.Equal("Quarterly Garden Plan", note.Data.Title); // the document's own title wins
        var md = note.Data.Markdown;
        Assert.Contains("> **Figure: Hive inspection checklist.** A checklist for inspecting a beehive.\n>\n> 1. Check the queen\n> 2. Count frames of brood", md);
        Assert.True(md.IndexOf("# Quarterly Garden Plan", StringComparison.Ordinal) < md.IndexOf("> **Figure", StringComparison.Ordinal));
        Assert.True(md.IndexOf("> **Figure", StringComparison.Ordinal) < md.IndexOf("Plant tomatoes", StringComparison.Ordinal));
        Assert.Single(vision.Calls);

        // A new version of the file with the same image: the stored description is reused.
        await using (var file = Fixture("figure.docx"))
            await new FileImportService(new IngestQueue()).ImportAsync(t.Store, "u", "figure.docx", file, new ImportOptions(Replace: true));
        Assert.True((await NoteAsync(t, note.Id)).Data.ExtractionPending);
        await Pipeline(Ai(vision)).ProcessNoteAsync(t.Store, note.Id, false, default);
        Assert.Single(vision.Calls);
        Assert.Contains("> **Figure: Hive inspection checklist.**", (await NoteAsync(t, note.Id)).Data.Markdown);
    }

    [Fact]
    public async Task A_description_from_the_uploader_replaces_the_vision_model()
    {
        await using var t = await TestStore.CreateAsync();
        var note = await ImportAsync(t, "sample.png", new ImportOptions(Description: "Checklist for **spring** hive inspections, drawn by the agent."));
        Assert.Equal("sample", note.Data.Title);
        Assert.Equal("# sample\n\nChecklist for **spring** hive inspections, drawn by the agent.\n", note.Data.Markdown);
        Assert.False(note.Data.ExtractionPending);
        Assert.Equal("agent", note.Data.ExtractedBy);

        var vision = Vision(Checklist);
        await Pipeline(Ai(vision)).ProcessNoteAsync(t.Store, note.Id, false, default);
        Assert.Empty(vision.Calls);

        // Documents keep their text below the description.
        var doc = await ImportAsync(t, "sample.docx", new ImportOptions(Description: "# Garden plan\nThe plan for this year."));
        Assert.Equal("Garden plan", doc.Data.Title);
        Assert.StartsWith("# Garden plan\nThe plan for this year.\n\n## Content\n\n# Quarterly Garden Plan", doc.Data.Markdown);
    }

    [Fact]
    public async Task A_failing_vision_model_keeps_the_file_pending_and_indexed()
    {
        await using var t = await TestStore.CreateAsync();
        var note = await ImportAsync(t, "sample.png");
        await Pipeline(Ai(new FakeChat(_ => "not json"))).ProcessNoteAsync(t.Store, note.Id, false, default);

        note = await NoteAsync(t, note.Id);
        Assert.True(note.Data.ExtractionPending);
        Assert.StartsWith("Could not describe the images", note.Data.IngestError);
        Assert.NotEmpty(t.Store.SnapshotChunks(note.Id));
    }

    [Fact]
    public async Task Images_are_supported_imports()
    {
        Assert.True(DocumentImporter.IsSupported("photo.JPG"));
        await using var file = Fixture("sample.png");
        var doc = await DocumentImporter.ImportAsync("sample.png", file);
        Assert.Equal(1, doc.Images);
        Assert.Equal("", doc.Markdown);
    }
}

internal static class StoreTestExtensions
{
    public static List<string> SnapshotChunks(this KnowledgeStore store, Guid noteId) =>
        store.GetSnapshotAsync().GetAwaiter().GetResult().Chunks.Values.Where(c => c.Data.NoteId == noteId).Select(c => c.Data.Text).ToList();
}
