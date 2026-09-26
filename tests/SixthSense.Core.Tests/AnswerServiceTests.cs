using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SixthSense.Core.AI;
using SixthSense.Core.Answering;
using SixthSense.Core.Model;
using SixthSense.Core.Retrieval;
using SixthSense.Core.Tests.Fakes;

namespace SixthSense.Core.Tests;

public class AnswerServiceTests
{
    private const string Answer = "Feed the starter daily with flour and water [1].";

    private static async Task<List<AskEvent>> Collect(IAsyncEnumerable<AskEvent> events)
    {
        var list = new List<AskEvent>();
        await foreach (var e in events) list.Add(e);
        return list;
    }

    private static async Task<(TestStore Store, Guid Starter)> Seed()
    {
        var t = await TestStore.CreateAsync();
        var starter = await t.Store.CreateNoteAsync(new NoteInput("Starter", "Feed the starter daily with flour and water."));
        await t.Store.CreateNoteAsync(new NoteInput("Postgres", "Tune vacuum thresholds for big tables."));
        return (t, starter.Id);
    }

    private static AnswerService Service(AiServices ai) =>
        new(ai, new HybridRetriever(ai), NullLogger<AnswerService>.Instance);

    [Fact]
    public async Task Streams_sources_first_then_a_grounded_answer()
    {
        var (t, starter) = await Seed();
        await using var _ = t;
        var chat = new FakeChat(_ => Answer);
        var events = await Collect(Service(new AiServices(chat, "fake", null, null)).AskAsync(t.Store, new AskRequest("how do I feed the starter")));

        Assert.Equal("sources", events[0].Type);
        var first = events[0].Sources![0];
        Assert.Equal(1, first.N);
        Assert.Equal(starter, first.NoteId);
        Assert.Equal("done", events[^1].Type);
        Assert.Equal(Answer, string.Concat(events.Where(e => e.Type == "delta").Select(e => e.Text)));

        var prompt = chat.Calls.Single().Last().Text;
        Assert.Contains("[1] Starter", prompt);
        Assert.Contains("how do I feed the starter", prompt);
        Assert.Equal(ChatRole.System, chat.Calls.Single()[0].Role);
    }

    [Fact]
    public async Task Without_a_chat_model_returns_references_and_an_explanation()
    {
        var (t, starter) = await Seed();
        await using var _ = t;
        var events = await Collect(Service(new AiServices(null, null, null, null)).AskAsync(t.Store, new AskRequest("starter flour")));

        Assert.Equal(starter, events[0].Sources![0].NoteId);
        Assert.Equal(AnswerService.NoChatModelMessage, Assert.Single(events, e => e.Type == "delta").Text);
        Assert.Equal("done", events[^1].Type);
    }

    [Fact]
    public async Task Follow_ups_are_rewritten_into_standalone_queries()
    {
        var (t, starter) = await Seed();
        await using var _ = t;
        var chat = new FakeChat(prompt => prompt.Contains("Follow-up:") ? "starter feeding flour water" : Answer);
        var history = new List<AskTurn> { new("user", "tell me about my sourdough"), new("assistant", "You keep a rye starter [1].") };
        var events = await Collect(Service(new AiServices(chat, "fake", null, null)).AskAsync(t.Store, new AskRequest("and how often do I feed it?", history)));

        Assert.Equal(2, chat.Calls.Count);                        // rewrite + answer
        Assert.Equal("starter feeding flour water", events[^1].Text); // query actually used
        Assert.Equal(starter, events[0].Sources![0].NoteId);
        var answerCall = chat.Calls[1];
        Assert.Contains(answerCall, m => m.Role == ChatRole.Assistant && m.Text.Contains("rye starter")); // history kept
    }

    [Fact]
    public async Task Questions_can_be_scoped_to_specific_notes()
    {
        var (t, _) = await Seed();
        await using var __ = t;
        var postgres = (await t.Store.GetSnapshotAsync()).FindNoteByTitle("Postgres")!;
        var chat = new FakeChat(_ => "Tune vacuum [1].");
        var events = await Collect(Service(new AiServices(chat, "fake", null, null))
            .AskAsync(t.Store, new AskRequest("how do I feed the starter", NoteIds: [postgres.Id])));

        Assert.All(events[0].Sources!, s => Assert.Equal(postgres.Id, s.NoteId));
        Assert.Contains("asking specifically about: “Postgres”", chat.Calls.Single().Last().Text);
    }

    [Fact]
    public async Task Global_mode_numbers_topic_sources()
    {
        await using var t = await TestStore.CreateAsync();
        var note = await t.Store.CreateNoteAsync(new NoteInput("Bread", "flour yeast"));
        var topic = await t.Store.CreateTopicAsync(new TopicData { Name = "Baking", Summary = "Bread and dough." }, null, null, null);
        await t.Store.SetNoteTopicAsync(note.Id, topic);

        var events = await Collect(Service(new AiServices(null, null, null, null)).AskAsync(t.Store, new AskRequest("baking dough", Mode: RetrievalMode.Global)));
        Assert.Contains(events[0].Sources!, s => s.Kind == "topic" && s.Id == topic && s.Title == "Baking");
    }
}
