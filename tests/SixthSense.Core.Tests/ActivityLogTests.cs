using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SixthSense.Core.AI;
using SixthSense.Core.Answering;
using SixthSense.Core.Model;
using SixthSense.Core.Retrieval;
using SixthSense.Core.Storage;
using SixthSense.Core.Tests.Fakes;

namespace SixthSense.Core.Tests;

public class ActivityLogTests
{
    private static ActivityEntry Entry(string name, string kind = ActivityKinds.Mcp, string? parent = null, DateTime? at = null, string? key = null) => new()
    {
        Kind = kind, Name = name, ParentId = parent, TimestampUtc = at ?? DateTime.UtcNow, KeyLabel = key, ArgsJson = $$"""{"query":"{{name}} args"}""",
    };

    [Fact]
    public async Task Lists_newest_first_with_paging_and_children()
    {
        await using var t = await TestStore.CreateAsync();
        var log = t.Store.Activity;
        var parent = Entry("search_knowledge", key: "Claude Code") with { NoteIds = [Guid.NewGuid()] };
        log.Add(parent);
        log.Add(Entry("embed:search", ActivityKinds.Ai, parent.Id));
        for (var i = 0; i < 5; i++) log.Add(Entry($"read_note{i}"));

        var first = log.Query(new ActivityQuery(Limit: 4));
        Assert.Equal(["read_note4", "read_note3", "read_note2", "read_note1"], first.Items.Select(e => e.Name));
        Assert.NotNull(first.Next);

        var second = log.Query(new ActivityQuery(Before: first.Next, Limit: 4));
        Assert.Equal(["read_note0", "search_knowledge"], second.Items.Select(e => e.Name)); // the AI call is a child, not top-level
        Assert.Null(second.Next);
        Assert.Equal(1, second.Items[^1].ChildCount);
        Assert.Equal(parent.NoteIds, second.Items[^1].NoteIds);

        Assert.Equal("embed:search", Assert.Single(log.Children(parent.Id)).Name);
        Assert.Equal("embed:search", Assert.Single(log.Query(new ActivityQuery(Kind: ActivityKinds.Ai)).Items).Name);
        Assert.Equal("search_knowledge", Assert.Single(log.Query(new ActivityQuery(Client: "Claude Code")).Items).Name);
        Assert.Equal("read_note3", Assert.Single(log.Query(new ActivityQuery(Text: "note3 args")).Items).Name);
    }

    [Fact]
    public async Task Summary_counts_agents_tools_and_notes()
    {
        await using var t = await TestStore.CreateAsync();
        var note = Guid.NewGuid();
        t.Store.Activity.Add(Entry("search_knowledge", key: "Cursor") with { NoteIds = [note] });
        t.Store.Activity.Add(Entry("read_note", key: "Cursor") with { NoteIds = [note] });
        t.Store.Activity.Add(Entry("read_note", key: "Claude") with { Status = "error" });
        t.Store.Activity.Add(Entry("chat:ask", ActivityKinds.Ai) with { InputTokens = 100, OutputTokens = 20 });
        t.Store.Activity.Add(Entry("old", at: DateTime.UtcNow.AddDays(-30)));

        var s = t.Store.Activity.Summary(DateTime.UtcNow.AddDays(-7));
        Assert.Equal(3, s.AgentCalls);
        Assert.Equal(1, s.AiCalls);
        Assert.Equal(1, s.Errors);
        Assert.Equal(100, s.AiInputTokens);
        Assert.Equal(1, s.NotesAccessed);
        Assert.Equal(("Cursor", 2), (s.Clients[0].Name, s.Clients[0].Count));
        Assert.Equal(("read_note", 2), (s.Tools[0].Name, s.Tools[0].Count));
    }

    [Fact]
    public async Task Prunes_by_age_and_count_and_can_be_cleared()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sixthsense-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var log = new ActivityLog(Path.Combine(dir, "k.db"), new ActivityOptions { RetentionDays = 10, MaxEntries = 3 });
            log.Add(Entry("ancient", at: DateTime.UtcNow.AddDays(-20))); // first write prunes: nothing yet
            for (var i = 0; i < 99; i++) log.Add(Entry($"call{i}"));
            log.Add(Entry("last")); // 101st write prunes again

            var names = log.Query(new ActivityQuery(Limit: 200)).Items.Select(e => e.Name).ToList();
            Assert.Equal(["last", "call98", "call97"], names);

            Assert.Equal(3, log.Clear());
            Assert.Empty(log.Query(new ActivityQuery()).Items);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Disabled_log_records_nothing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sixthsense-tests", Guid.NewGuid().ToString("n"));
        await using var store = await KnowledgeStore.OpenAsync(Path.Combine(dir, "k.db"), new ActivityOptions { Enabled = false });
        store.Activity.Add(Entry("search_knowledge"));
        Assert.Empty(store.Activity.Query(new ActivityQuery()).Items);
    }

    [Fact]
    public async Task Ai_calls_are_logged_inside_a_scope_only()
    {
        await using var t = await TestStore.CreateAsync();
        var chat = new ActivityChatClient(new FakeChat(_ => "ok"), "Fake:model");

        await chat.GetResponseAsync("outside any scope");
        Assert.Empty(t.Store.Activity.Query(new ActivityQuery(Kind: ActivityKinds.Ai)).Items);

        var note = Guid.NewGuid();
        using (AiActivity.BeginParent("parent1"))
        using (AiActivity.Begin(t.Store, "ingest", note))
            await chat.GetResponseAsync("extract entities from my note");

        var e = Assert.Single(t.Store.Activity.Query(new ActivityQuery(Kind: ActivityKinds.Ai)).Items);
        Assert.Equal("chat:ingest", e.Name);
        Assert.Equal("Fake:model", e.Model);
        Assert.Equal("parent1", e.ParentId);
        Assert.Equal([note], e.NoteIds);
        Assert.Contains("extract entities from my note", e.ArgsJson);
    }

    [Fact]
    public async Task Streamed_answers_are_logged_under_ask()
    {
        await using var t = await TestStore.CreateAsync();
        await t.Store.CreateNoteAsync(new NoteInput("Starter", "Feed the starter daily."));
        var ai = new AiServices(new ActivityChatClient(new FakeChat(_ => "Feed it daily [1]."), "Fake:model"), "model", null, null);
        var answers = new AnswerService(ai, new HybridRetriever(ai), NullLogger<AnswerService>.Instance);

        await foreach (var _ in answers.AskAsync(t.Store, new AskRequest("how do I feed the starter"))) { }

        var e = Assert.Single(t.Store.Activity.Query(new ActivityQuery(Kind: ActivityKinds.Ai)).Items);
        Assert.Equal("chat:ask", e.Name);
        Assert.Contains("\"responseChars\":18", e.ArgsJson);
    }
}
