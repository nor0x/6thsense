using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SixthSense.Core.AI;
using SixthSense.Core.Retrieval;
using SixthSense.Core.Storage;

namespace SixthSense.Core.Answering;

public sealed record AskTurn(string Role, string Content);

/// <param name="NoteIds">Ask about these notes / imported files only.</param>
public sealed record AskRequest(string Question, IReadOnlyList<AskTurn>? History = null, RetrievalMode Mode = RetrievalMode.Local, int TopK = 8, IReadOnlyList<Guid>? NoteIds = null);

public sealed record AnswerSource(int N, string Kind, Guid Id, Guid? NoteId, string Title, string? HeadingPath, string Excerpt);

/// <summary>One server-sent event of an answer: <c>sources</c> first, then <c>delta</c>s, then <c>done</c> (or <c>error</c>).</summary>
public sealed record AskEvent(string Type, IReadOnlyList<AnswerSource>? Sources = null, string? Text = null)
{
    public static AskEvent SourcesOf(IReadOnlyList<AnswerSource> sources) => new("sources", sources);
    public static AskEvent Delta(string text) => new("delta", Text: text);
    public static AskEvent Done(string? query = null) => new("done", Text: query);
    public static AskEvent Error(string message) => new("error", Text: message);
}

/// <summary>
/// Retrieval-augmented answering: retrieves with <see cref="HybridRetriever"/>, numbers the sources,
/// and streams a grounded answer that cites them as [n].
/// </summary>
public sealed class AnswerService(AiServices ai, HybridRetriever retriever, ILogger<AnswerService> logger)
{
    private const int MaxHistoryTurns = 6;
    private const int MaxExcerptChars = 1200;

    public const string NoChatModelMessage =
        "No chat model is configured, so I can't write an answer — but these are the most relevant parts of your knowledge. " +
        "Configure `Ai:Chat` (see the README) to get generated answers.";

    private const string SystemPrompt = """
        You are SixthSense, the user's personal knowledge assistant. Answer using ONLY the numbered sources from the user's own notes.
        Rules:
        - Cite every claim with its source number in square brackets, e.g. [1] or [2][3]. Never invent source numbers.
        - If the sources don't contain the answer, say so plainly and mention what related knowledge exists, if any.
        - Be concise; use markdown (short paragraphs, lists) where it helps.
        - Answer in the language of the question.
        """;

    public async IAsyncEnumerable<AskEvent> AskAsync(KnowledgeStore store, AskRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var history = (request.History ?? []).Where(t => !string.IsNullOrWhiteSpace(t.Content)).TakeLast(MaxHistoryTurns).ToList();

        // 1. follow-ups become standalone search queries
        var query = request.Question.Trim();
        if (history.Count > 0 && ai.Chat is { } rewriter)
            query = await RewriteAsync(store, rewriter, history, query, ct);

        // 2. retrieve + number sources
        var retrieval = await retriever.RetrieveAsync(store, new RetrievalRequest(query, request.Mode, request.TopK, NoteIds: request.NoteIds), ct);
        var sources = NumberSources(retrieval);
        yield return AskEvent.SourcesOf(sources);

        if (ai.Chat is not { } chat)
        {
            yield return AskEvent.Delta(NoChatModelMessage);
            yield return AskEvent.Done(query);
            yield break;
        }

        // 3. stream a grounded answer
        var messages = BuildMessages(history, request.Question.Trim(), sources, retrieval);
        // The scope is only read when the call is made, so it can end right away (it would not survive the yields anyway).
        IAsyncEnumerator<ChatResponseUpdate> stream;
        using (AiActivity.Begin(store, "ask"))
            stream = chat.GetStreamingResponseAsync(messages, cancellationToken: ct).GetAsyncEnumerator(ct);
        string? error = null;
        try
        {
            while (true)
            {
                string? text = null;
                try
                {
                    if (!await stream.MoveNextAsync()) break;
                    text = stream.Current.Text;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Answer generation failed");
                    error = ex.Message;
                    break;
                }
                if (!string.IsNullOrEmpty(text)) yield return AskEvent.Delta(text);
            }
        }
        finally
        {
            await stream.DisposeAsync();
        }

        yield return error is null ? AskEvent.Done(query) : AskEvent.Error(error);
    }

    public static IReadOnlyList<AnswerSource> NumberSources(RetrievalResult r)
    {
        var sources = new List<AnswerSource>();
        foreach (var c in r.Chunks)
        {
            var excerpt = c.Text.Trim();
            if (excerpt.Length > MaxExcerptChars) excerpt = excerpt[..MaxExcerptChars] + "…";
            sources.Add(new AnswerSource(sources.Count + 1, "note", c.NoteId, c.NoteId, c.NoteTitle, c.HeadingPath, excerpt));
        }
        foreach (var t in r.Topics)
        {
            var notes = t.Notes.Count > 0 ? "\nNotes: " + string.Join(", ", t.Notes.Select(n => n.Title)) : "";
            sources.Add(new AnswerSource(sources.Count + 1, "topic", t.Id, null, t.Name, null, t.Summary + notes));
        }
        return sources;
    }

    internal static List<ChatMessage> BuildMessages(IReadOnlyList<AskTurn> history, string question, IReadOnlyList<AnswerSource> sources, RetrievalResult r)
    {
        var messages = new List<ChatMessage> { new(ChatRole.System, SystemPrompt) };
        foreach (var turn in history)
            messages.Add(new ChatMessage(turn.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) ? ChatRole.Assistant : ChatRole.User, turn.Content));

        var sb = new StringBuilder("## Sources\n");
        if (sources.Count == 0) sb.AppendLine("(no matching notes found)");
        foreach (var s in sources)
        {
            var heading = s.Kind == "topic" ? $"Topic: {s.Title}" : s.HeadingPath?.Replace(" > ", " › ") ?? s.Title;
            sb.Append('[').Append(s.N).Append("] ").AppendLine(heading).AppendLine(s.Excerpt).AppendLine();
        }
        if (r.Entities.Count > 0)
        {
            sb.AppendLine("## Background (knowledge graph, not citable)");
            foreach (var e in r.Entities.Take(8))
            {
                sb.AppendLine($"- {e.Name} ({e.Type}): {e.Description}");
                foreach (var rel in e.Relations.Take(3)) sb.AppendLine($"  - {rel}");
            }
            sb.AppendLine();
        }
        if (r.Scope is { Count: > 0 })
            sb.Append("The user is asking specifically about: ").AppendJoin(", ", r.Scope.Select(n => $"“{n.Title}”")).AppendLine().AppendLine();
        sb.Append("## Question\n").Append(question);
        messages.Add(new ChatMessage(ChatRole.User, sb.ToString().ReplaceLineEndings("\n")));
        return messages;
    }

    private async Task<string> RewriteAsync(KnowledgeStore store, IChatClient chat, IReadOnlyList<AskTurn> history, string question, CancellationToken ct)
    {
        using var activity = AiActivity.Begin(store, "ask-rewrite");
        try
        {
            var transcript = string.Join("\n", history.Select(t => $"{t.Role}: {Truncate(t.Content, 600)}"));
            var response = await chat.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, "Rewrite the user's follow-up question into a standalone search query for their notes. Reply with the query only, no quotes."),
                new ChatMessage(ChatRole.User, $"Conversation:\n{transcript}\n\nFollow-up: {question}"),
            ], cancellationToken: ct);
            var rewritten = response.Text.Trim().Trim('"');
            return rewritten.Length is > 0 and < 500 ? rewritten : question;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Query rewrite failed; using the question as-is");
            return question;
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
