using SixthSense.Core.Model;
using SixthSense.Core.Tests.Fakes;

namespace SixthSense.Core.Tests;

public class KnowledgeStoreTests
{
    [Fact]
    public async Task Note_crud_round_trip_persists_across_reopen()
    {
        await using var t = await TestStore.CreateAsync();
        var note = await t.Store.CreateNoteAsync(new NoteInput("Hello", "# Hi\nworld", "Projects/Alpha", ["x"]));
        Assert.Equal("Projects/Alpha", note.FolderPath);

        var updated = await t.Store.UpdateNoteAsync(note.Id, new NotePatch(Title: "Hello 2", Canvas: new CanvasPosition(10, 20)));
        Assert.Equal("Hello 2", updated!.Title);
        Assert.Equal(10, updated.Canvas!.X);
        Assert.Equal("# Hi\nworld", updated.Markdown);

        var path = t.Store.FilePath;
        await t.Store.DisposeAsync();
        await using var reopened = await Storage.KnowledgeStore.OpenAsync(path);
        var again = await reopened.GetNoteAsync(note.Id);
        Assert.Equal("Hello 2", again!.Title);
        Assert.Equal(["x"], again.Tags);
    }

    [Fact]
    public async Task Wikilinks_resolve_including_notes_created_later()
    {
        await using var t = await TestStore.CreateAsync();
        var a = await t.Store.CreateNoteAsync(new NoteInput("A", "links to [[B]]"));
        var s1 = await t.Store.GetSnapshotAsync();
        Assert.Empty(s1.Out(a.Id, Rel.LinksTo));

        var b = await t.Store.CreateNoteAsync(new NoteInput("B", "target"));
        var s2 = await t.Store.GetSnapshotAsync();
        Assert.Equal(b.Id, Assert.Single(s2.Out(a.Id, Rel.LinksTo)).To);

        await t.Store.UpdateNoteAsync(a.Id, new NotePatch(Markdown: "no links"));
        Assert.Empty((await t.Store.GetSnapshotAsync()).Out(a.Id, Rel.LinksTo));
    }

    [Fact]
    public async Task Updating_a_note_keeps_its_vector_and_delete_cleans_up()
    {
        await using var t = await TestStore.CreateAsync();
        var n = await t.Store.CreateNoteAsync(new NoteInput("Vec", "text"));
        var v = FakeEmbeddings.Embed("some text");
        await t.Store.SetNodeVectorAsync(n.Id, v, "fake", "text");
        await t.Store.ReplaceChunksAsync(n.Id, [(new ChunkData { NoteId = n.Id, Text = "chunk" }, v)], "fake");

        await t.Store.UpdateNoteAsync(n.Id, new NotePatch(Title: "Vec 2"));
        var vectors = await t.Store.GetVectorsAsync([n.Id]);
        Assert.True(vectors.ContainsKey(n.Id));

        var hits = await t.Store.VectorSearchAsync(Labels.Chunk, v, 5);
        Assert.Single(hits);

        Assert.True(await t.Store.DeleteNoteAsync(n.Id));
        var s = await t.Store.GetSnapshotAsync();
        Assert.Empty(s.Notes);
        Assert.Empty(s.Chunks);
        Assert.Empty(s.Edges);
        Assert.Empty(await t.Store.VectorSearchAsync(Labels.Chunk, v, 5));
    }

    [Fact]
    public async Task Topic_hierarchy_and_assignment()
    {
        await using var t = await TestStore.CreateAsync();
        var n = await t.Store.CreateNoteAsync(new NoteInput("N"));
        var root = await t.Store.CreateTopicAsync(new TopicData { Name = "Root" }, null, null, null);
        var child = await t.Store.CreateTopicAsync(new TopicData { Name = "Child", Level = 1 }, root, null, null);
        await t.Store.SetNoteTopicAsync(n.Id, child);

        var s = await t.Store.GetSnapshotAsync();
        Assert.Equal(child, s.TopicOf(n.Id));
        Assert.Equal(["Root", "Child"], s.TopicPath(child).Select(p => p.Data.Name));

        var renamed = await t.Store.UpdateTopicAsync(child, new TopicPatch(Name: "Renamed", ClearParent: true));
        Assert.True(renamed!.Locked);
        Assert.Null(renamed.ParentId);
    }
}
