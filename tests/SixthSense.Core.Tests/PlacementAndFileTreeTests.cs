using Microsoft.Extensions.Logging.Abstractions;
using SixthSense.Core.AI;
using SixthSense.Core.Ingest;
using SixthSense.Core.Model;
using SixthSense.Core.Tests.Fakes;
using SixthSense.Core.Topics;
using SixthSense.Core.Views;

namespace SixthSense.Core.Tests;

public class PlacementAndFileTreeTests
{
    private static AiServices Ai(FakeChat? chat = null) => new(chat, chat is null ? null : "fake-chat", new FakeEmbeddings(), "fake:embed");

    private static IngestPipeline Pipeline(AiServices ai) =>
        new(ai, new MarkdownChunker(), new PlacementService(ai, NullLogger<PlacementService>.Instance), NullLogger<IngestPipeline>.Instance);

    private static FakeChat Chat(string placement) => new(prompt =>
        prompt.Contains("Which folder") ? placement : """{"entities":[],"relations":[]}""");

    private static async Task<Guid> TopicAsync(TestStore t, string name, string about, Guid? parent = null) =>
        await t.Store.CreateTopicAsync(new TopicData { Name = name }, parent, FakeEmbeddings.Embed(about), "fake:embed");

    private static async Task<Note> AddAsync(TestStore t, IngestPipeline pipeline, string title, string text, string? folder = null)
    {
        var n = await t.Store.CreateNoteAsync(new NoteInput(title, text, folder));
        await t.Store.UpdateNoteDataAsync(n.Id, d => d.PlacementPending = folder is null);
        await pipeline.ProcessNoteAsync(t.Store, n.Id, false, default);
        return n;
    }

    [Fact]
    public async Task Places_a_note_into_the_most_similar_existing_topic()
    {
        await using var t = await TestStore.CreateAsync();
        var databases = await TopicAsync(t, "Databases", "postgres index query");
        await TopicAsync(t, "Cooking", "bread flour yeast");

        var n = await AddAsync(t, Pipeline(Ai()), "postgres", "postgres index query");

        var s = await t.Store.GetSnapshotAsync();
        Assert.Equal(databases, s.TopicOf(n.Id));
        Assert.False(s.Notes[n.Id].Data.PlacementPending);
        Assert.Null(s.Notes[n.Id].Data.FolderPath); // topics are not pins
    }

    [Fact]
    public async Task Uses_folders_the_user_made()
    {
        await using var t = await TestStore.CreateAsync();
        var pipeline = Pipeline(Ai());
        await TopicAsync(t, "Cooking", "bread flour yeast");
        await AddAsync(t, pipeline, "Apollo", "rocket launch engine", folder: "Projects/Apollo");

        var n = await AddAsync(t, pipeline, "rocket", "rocket launch engine");

        Assert.Equal("Projects/Apollo", (await t.Store.GetSnapshotAsync()).Notes[n.Id].Data.FolderPath);
    }

    [Fact]
    public async Task Asks_the_chat_model_and_creates_a_subfolder_when_nothing_fits()
    {
        await using var t = await TestStore.CreateAsync();
        var cooking = await TopicAsync(t, "Cooking", "pasta sauce tomato");
        await TopicAsync(t, "Databases", "postgres index query");
        var chat = Chat("""{"path":"Cooking/Baking","isNew":true,"summary":"Bread and cakes."}""");

        var n = await AddAsync(t, Pipeline(Ai(chat)), "Sourdough", "sourdough starter flour water");

        var s = await t.Store.GetSnapshotAsync();
        var topic = s.TopicOf(n.Id)!.Value;
        Assert.Equal(["Cooking", "Baking"], s.TopicPath(topic).Select(p => p.Data.Name));
        Assert.Equal(cooking, s.ParentTopicOf(topic));
        Assert.Equal("Bread and cakes.", s.Topics[topic].Data.Summary);
        Assert.Contains(chat.Calls, c => c.Any(m => m.Text.Contains("Cooking")));
    }

    [Fact]
    public async Task Leaves_notes_unsorted_without_a_fit_and_never_puts_files_at_the_root()
    {
        await using var t = await TestStore.CreateAsync();
        await TopicAsync(t, "Databases", "postgres index query");
        var n = await AddAsync(t, Pipeline(Ai()), "Sourdough", "sourdough starter flour water");
        var pending = await t.Store.CreateNoteAsync(new NoteInput("Fresh", "not yet analyzed"));

        var s = await t.Store.GetSnapshotAsync();
        Assert.Null(s.TopicOf(n.Id));
        var tree = FileTree.Build(s, t.Store.Cursor);
        Assert.DoesNotContain(tree.Items, i => i.Kind == FileTree.File && i.ParentId == FileTree.RootId);
        Assert.Equal(FileTree.UnsortedId, tree.Items.Single(i => i.NoteId == n.Id).ParentId);
        var fresh = tree.Items.Single(i => i.NoteId == pending.Id);
        Assert.Equal(FileTree.InboxId, fresh.ParentId);
        Assert.Equal("processing", fresh.State);
    }

    [Fact]
    public async Task File_tree_has_stable_ids_and_valid_unique_names()
    {
        await using var t = await TestStore.CreateAsync();
        var topic = await TopicAsync(t, "Work: Q1?", "x");
        var a = await t.Store.CreateNoteAsync(new NoteInput("Plan", "one"));
        var b = await t.Store.CreateNoteAsync(new NoteInput("Plan", "two"));
        var c = await t.Store.CreateNoteAsync(new NoteInput("CON", "three", "Mine/Sub"));
        foreach (var n in new[] { a, b }) await t.Store.SetNoteTopicAsync(n.Id, topic);
        await t.Store.UpdateMetaAsync(m => m.Folders.Add("Empty"));

        var tree = FileTree.Build(await t.Store.GetSnapshotAsync(), t.Store.Cursor);
        var folder = tree.Items.Single(i => i.Id == FileTree.TopicItemId(topic));
        Assert.Equal("Work_ Q1_", folder.Name);
        Assert.Equal(FileTree.RootId, folder.ParentId);
        Assert.Equal(["Plan (2).md", "Plan.md"], tree.Items.Where(i => i.ParentId == folder.Id).Select(i => i.Name).Order());
        Assert.Equal("Plan.md", tree.Items.Single(i => i.NoteId == a.Id).Name); // older note keeps the plain name
        Assert.Equal("_CON.md", tree.Items.Single(i => i.NoteId == c.Id).Name);
        Assert.Equal(FileTree.FolderId("Mine/Sub"), tree.Items.Single(i => i.NoteId == c.Id).ParentId);
        Assert.Contains(tree.Items, i => i.Id == FileTree.FolderId("Empty") && i.ParentId == FileTree.RootId);

        // Same content → same version; any change → new version
        Assert.Equal(tree.Version, FileTree.Build(await t.Store.GetSnapshotAsync(), t.Store.Cursor).Version);
        await t.Store.UpdateNoteAsync(a.Id, new NotePatch(Markdown: "changed"));
        Assert.NotEqual(tree.Version, FileTree.Build(await t.Store.GetSnapshotAsync(), t.Store.Cursor).Version);
    }

    [Fact]
    public async Task Reorganizing_again_keeps_topic_ids_and_names()
    {
        await using var t = await TestStore.CreateAsync();
        var ai = Ai();
        var pipeline = Pipeline(ai);
        var topics = new TopicService(ai, NullLogger<TopicService>.Instance);
        string[] texts = ["bread flour yeast dough", "pasta flour egg dough", "pizza dough yeast flour", "cake flour sugar egg",
            "postgres index query planner", "mysql index query tuning", "sqlite index query file", "postgres vacuum index query"];
        foreach (var (text, i) in texts.Select((x, i) => (x, i)))
            await AddAsync(t, pipeline, $"Note {i}", text);

        await topics.ReorganizeAsync(t.Store, default);
        var before = (await t.Store.GetSnapshotAsync()).Topics.ToDictionary(x => x.Key, x => x.Value.Data.Name);
        Assert.NotEmpty(before);

        await topics.ReorganizeAsync(t.Store, default);
        var after = (await t.Store.GetSnapshotAsync()).Topics.ToDictionary(x => x.Key, x => x.Value.Data.Name);
        Assert.Equal(before, after);
        Assert.False(await topics.ShouldReorganizeAsync(t.Store, default)); // just reorganized
    }

    [Fact]
    public async Task Wait_for_change_completes_on_the_next_write()
    {
        await using var t = await TestStore.CreateAsync();
        var cursor = t.Store.Cursor;
        var wait = t.Store.WaitForChangeAsync(cursor, default);
        Assert.False(wait.IsCompleted);
        await t.Store.CreateNoteAsync(new NoteInput("x"));
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(t.Store.WaitForChangeAsync(cursor, default).IsCompleted); // stale cursor returns at once
    }
}
