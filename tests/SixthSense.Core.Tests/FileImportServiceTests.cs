using System.Text;
using SixthSense.Core.Ingest;
using SixthSense.Core.Storage;

namespace SixthSense.Core.Tests;

public class FileImportServiceTests
{
    private static MemoryStream Text(string s) => new(Encoding.UTF8.GetBytes(s));

    [Fact]
    public async Task Imports_a_file_as_a_note_with_its_file_name_and_queues_ingest()
    {
        await using var t = await TestStore.CreateAsync();
        var queue = new IngestQueue();
        var r = await new FileImportService(queue).ImportAsync(t.Store, "u", "Plan.md", Text("# Launch plan\nShip it."), "Projects");

        Assert.Null(r.Error);
        Assert.False(r.Replaced);
        var s = await t.Store.GetSnapshotAsync();
        var note = s.Notes[r.NoteId!.Value];
        Assert.Equal("Launch plan", note.Data.Title);
        Assert.Equal("Projects", note.Data.FolderPath);
        Assert.Equal("Plan.md", KnowledgeSnapshot.FileNameOf(note));
        Assert.Equal("Plan.md", s.ToSummary(note).FileName);
        Assert.Same(note, s.FindNoteByFileName("plan.md"));
        Assert.Equal(1, queue.GetStatus("u").Pending);
    }

    [Fact]
    public async Task Replace_updates_the_note_imported_from_the_same_file()
    {
        await using var t = await TestStore.CreateAsync();
        var importer = new FileImportService(new IngestQueue());
        var first = await importer.ImportAsync(t.Store, "u", "notes.txt", Text("version one"));
        var second = await importer.ImportAsync(t.Store, "u", "notes.txt", Text("version two"), replace: true);
        var third = await importer.ImportAsync(t.Store, "u", "notes.txt", Text("version three"));

        Assert.True(second.Replaced);
        Assert.Equal(first.NoteId, second.NoteId);
        Assert.NotEqual(first.NoteId, third.NoteId);
        var s = await t.Store.GetSnapshotAsync();
        Assert.Contains("version two", s.Notes[first.NoteId!.Value].Data.Markdown);
        Assert.Equal(2, s.Notes.Count);
    }

    [Fact]
    public async Task Unsupported_files_become_a_note_describing_the_file_and_keep_the_original()
    {
        await using var t = await TestStore.CreateAsync();
        var r = await new FileImportService(new IngestQueue()).ImportAsync(t.Store, "u", "photo.xyz", Text("??"),
            new ImportOptions(AutoPlace: true, Hint: "Trip/photo.xyz", ClientId: "c1"));
        Assert.Null(r.Error);
        var s = await t.Store.GetSnapshotAsync();
        var note = s.Notes[r.NoteId!.Value];
        Assert.Equal("photo", note.Data.Title);
        Assert.Contains("Trip/photo.xyz", note.Data.Markdown);
        Assert.True(note.Data.PlacementPending);
        Assert.True(note.Data.HasBlob);
        Assert.Equal(2, note.Data.FileSize);

        var blob = t.Store.GetBlob(note.Id)!.Value;
        Assert.Equal("photo.xyz", blob.Info.FileName);
        Assert.Equal("??"u8.ToArray(), blob.Data);

        // Same client upload id → same note (safe retries)
        var again = await new FileImportService(new IngestQueue()).ImportAsync(t.Store, "u", "photo.xyz", Text("??"), new ImportOptions(ClientId: "c1"));
        Assert.Equal(r.NoteId, again.NoteId);

        await t.Store.DeleteNoteAsync(note.Id);
        Assert.Null(t.Store.GetBlob(note.Id));
    }

    [Fact]
    public async Task Markdown_files_keep_their_name_but_no_separate_original()
    {
        await using var t = await TestStore.CreateAsync();
        var r = await new FileImportService(new IngestQueue()).ImportAsync(t.Store, "u", "todo.md", Text("# Todo\n- a"));
        var note = (await t.Store.GetSnapshotAsync()).Notes[r.NoteId!.Value];
        Assert.Equal("todo.md", note.Data.FileName);
        Assert.False(note.Data.HasBlob);
        Assert.Null(t.Store.GetBlob(note.Id));
    }
}
