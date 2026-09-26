using Microsoft.Extensions.Logging.Abstractions;
using SixthSense.Core.AI;
using SixthSense.Core.Ingest;
using SixthSense.Core.Model;
using SixthSense.Core.Retrieval;
using SixthSense.Core.Tests.Fakes;
using SixthSense.Core.Topics;
using SixthSense.Core.Views;

namespace SixthSense.Core.Tests;

public class PipelineAndRetrievalTests
{
    private static readonly Dictionary<string, string> Extractions = new()
    {
        ["Postgres tuning"] = """{"entities":[{"name":"PostgreSQL","type":"technology","description":"Relational database"},{"name":"VACUUM","type":"concept","description":"Maintenance command"}],"relations":[{"source":"VACUUM","target":"PostgreSQL","description":"maintains tables of"}]}""",
        ["Backups"] = """{"entities":[{"name":"postgresql","type":"technology","description":"DB"},{"name":"pg_dump","type":"technology","description":"Backup tool"}],"relations":[{"source":"pg_dump","target":"postgresql","description":"backs up"}]}""",
    };

    private static AiServices Ai(bool chat) => new(
        chat ? new FakeChat(prompt =>
        {
            foreach (var (title, json) in Extractions) if (prompt.Contains("# " + title)) return json;
            if (prompt.Contains("Name this group")) return """{"name":"Cluster","summary":"A group of notes."}""";
            return """{"entities":[],"relations":[]}""";
        }) : null,
        chat ? "fake-chat" : null,
        new FakeEmbeddings(),
        "fake:embed");

    private static IngestPipeline Pipeline(AiServices ai) =>
        new(ai, new MarkdownChunker(), new PlacementService(ai, NullLogger<PlacementService>.Instance), NullLogger<IngestPipeline>.Instance);

    [Fact]
    public async Task Ingest_builds_chunks_entities_and_merges_entity_names()
    {
        await using var t = await TestStore.CreateAsync();
        var ai = Ai(chat: true);
        var pipeline = Pipeline(ai);
        var a = await t.Store.CreateNoteAsync(new NoteInput("Postgres tuning", "# Autovacuum\nTune VACUUM thresholds for big tables."));
        var b = await t.Store.CreateNoteAsync(new NoteInput("Backups", "Nightly pg_dump of the database."));

        Assert.True(await pipeline.ProcessNoteAsync(t.Store, a.Id, false, default));
        Assert.True(await pipeline.ProcessNoteAsync(t.Store, b.Id, false, default));
        Assert.False(await pipeline.ProcessNoteAsync(t.Store, b.Id, false, default)); // unchanged → skipped

        var s = await t.Store.GetSnapshotAsync();
        Assert.Equal(3, s.Entities.Count); // PostgreSQL merged case-insensitively
        var pg = s.Entities.Values.Single(e => e.Data.Name == "PostgreSQL");
        Assert.Equal(2, s.In(pg.Id, Rel.Mentions).Count());
        Assert.Equal(2, s.In(pg.Id, Rel.RelatedTo).Count());
        Assert.NotEmpty(s.Chunks);

        // Deleting a note removes its now-orphaned entities
        await t.Store.DeleteNoteAsync(b.Id);
        s = await t.Store.GetSnapshotAsync();
        Assert.DoesNotContain(s.Entities.Values, e => e.Data.Name == "pg_dump");
    }

    [Fact]
    public async Task Retrieval_finds_relevant_chunks_and_graph_context()
    {
        await using var t = await TestStore.CreateAsync();
        var ai = Ai(chat: true);
        var pipeline = Pipeline(ai);
        var a = await t.Store.CreateNoteAsync(new NoteInput("Postgres tuning", "# Autovacuum\nTune VACUUM thresholds for big tables. See [[Backups]]."));
        var b = await t.Store.CreateNoteAsync(new NoteInput("Backups", "Nightly pg_dump of the database."));
        var c = await t.Store.CreateNoteAsync(new NoteInput("Sourdough", "Feed the starter with flour and water daily."));
        foreach (var n in new[] { a, b, c }) await pipeline.ProcessNoteAsync(t.Store, n.Id, false, default);

        var result = await new HybridRetriever(ai).RetrieveAsync(t.Store, new RetrievalRequest("how to tune vacuum thresholds", TopK: 1));
        Assert.Equal(a.Id, result.Chunks[0].NoteId);
        Assert.Contains(result.Entities, e => e.Name == "VACUUM");
        Assert.Contains(result.RelatedNotes, r => r.Id == b.Id);
        Assert.Contains("note:" + a.Id, result.Markdown);

        var sourdough = await new HybridRetriever(ai).RetrieveAsync(t.Store, new RetrievalRequest("starter flour", TopK: 1));
        Assert.Equal(c.Id, sourdough.Chunks[0].NoteId);
    }

    [Fact]
    public async Task Scoped_retrieval_only_returns_chunks_of_the_scoped_notes()
    {
        await using var t = await TestStore.CreateAsync();
        var ai = Ai(chat: false);
        var pipeline = Pipeline(ai);
        var a = await t.Store.CreateNoteAsync(new NoteInput("Postgres tuning", "Tune VACUUM thresholds for big tables."));
        var b = await t.Store.CreateNoteAsync(new NoteInput("Report", "Revenue grew in the third quarter. Vacuum costs were mentioned once."));
        foreach (var n in new[] { a, b }) await pipeline.ProcessNoteAsync(t.Store, n.Id, false, default);

        var r = await new HybridRetriever(ai).RetrieveAsync(t.Store, new RetrievalRequest("tune vacuum thresholds", NoteIds: [b.Id]));
        Assert.NotEmpty(r.Chunks);
        Assert.All(r.Chunks, c => Assert.Equal(b.Id, c.NoteId));
        Assert.Equal(b.Id, Assert.Single(r.Scope!).Id);
        Assert.Contains("Scoped to: Report", r.Markdown);
    }

    [Fact]
    public async Task Scoped_retrieval_returns_the_whole_file_when_it_fits_and_ranks_within_it_otherwise()
    {
        await using var t = await TestStore.CreateAsync();
        var ai = Ai(chat: false);
        var pipeline = Pipeline(ai);
        var sections = Enumerable.Range(1, 12).Select(i => $"## Section {i}\n" + string.Join(" ", Enumerable.Repeat($"filler{i} text", 120)));
        var doc = await t.Store.CreateNoteAsync(new NoteInput("Handbook", string.Join("\n\n", sections) + "\n\n## Holidays\nThere are 25 paid holiday days."));
        await pipeline.ProcessNoteAsync(t.Store, doc.Id, false, default);
        var chunkCount = (await t.Store.GetSnapshotAsync()).Chunks.Count;
        Assert.True(chunkCount > 5);

        // big budget: every chunk, in document order
        var whole = await new HybridRetriever(ai).RetrieveAsync(t.Store, new RetrievalRequest("summarize", MaxTokens: 100_000, NoteIds: [doc.Id]));
        Assert.Equal(chunkCount, whole.Chunks.Count);
        Assert.Contains("Section 1", whole.Chunks[0].HeadingPath);
        Assert.Contains("Holidays", whole.Chunks[^1].Text);

        // small budget: ranked, best match first
        var ranked = await new HybridRetriever(ai).RetrieveAsync(t.Store, new RetrievalRequest("paid holiday days", TopK: 3, MaxTokens: 1000, NoteIds: [doc.Id]));
        Assert.Equal(3, ranked.Chunks.Count);
        Assert.Contains("holiday", ranked.Chunks[0].Text);
    }

    [Fact]
    public async Task Keyword_search_works_without_any_ai_and_before_ingest()
    {
        await using var t = await TestStore.CreateAsync();
        var n = await t.Store.CreateNoteAsync(new NoteInput("MCP test", "Remembered via **stdio**."));
        var r = await new HybridRetriever(new AiServices(null, null, null, null)).RetrieveAsync(t.Store, new RetrievalRequest("stdio"));
        Assert.Equal(n.Id, Assert.Single(r.Chunks).NoteId);
    }

    [Fact]
    public async Task Reorganize_creates_topics_and_views_reflect_them()
    {
        await using var t = await TestStore.CreateAsync();
        var ai = Ai(chat: false);
        var pipeline = Pipeline(ai);
        var topics = new TopicService(ai, NullLogger<TopicService>.Instance);
        string[] cooking = ["bread flour yeast dough", "pasta flour egg dough", "pizza dough yeast flour", "cake flour sugar egg"];
        string[] databases = ["postgres index query planner", "mysql index query tuning", "sqlite index query file", "postgres vacuum index query"];
        foreach (var (text, i) in cooking.Concat(databases).Select((x, i) => (x, i)))
        {
            var n = await t.Store.CreateNoteAsync(new NoteInput($"Note {i}", text));
            await pipeline.ProcessNoteAsync(t.Store, n.Id, false, default);
        }

        Assert.True(await topics.ShouldReorganizeAsync(t.Store, default));
        await topics.ReorganizeAsync(t.Store, default);
        var s = await t.Store.GetSnapshotAsync();
        Assert.NotEmpty(s.Topics);
        Assert.All(s.Notes.Keys, id => Assert.NotNull(s.TopicOf(id)));

        var tree = ViewService.Tree(s);
        Assert.All(tree.Children, c => Assert.Equal("folder", c.Kind));
        var topicTree = ViewService.Topics(s);
        Assert.Equal(8, topicTree.Children.Sum(c => c.NoteCount));

        // Locked topics survive reorganization
        var first = s.Topics.Keys.First();
        await t.Store.UpdateTopicAsync(first, new TopicPatch(Name: "Mine"));
        await topics.ReorganizeAsync(t.Store, default);
        s = await t.Store.GetSnapshotAsync();
        Assert.Contains(s.Topics.Values, x => x.Data.Name == "Mine");
    }
}
