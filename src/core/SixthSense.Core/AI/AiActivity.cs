using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using SixthSense.Core.Storage;

namespace SixthSense.Core.AI;

/// <summary>
/// Ambient context for calls to the AI provider: whose knowledge they are made for, why, and which agent call
/// (MCP tool / API request) caused them. <see cref="ActivityChatClient"/> and <see cref="ActivityEmbeddingGenerator"/>
/// log every call made inside a scope to that store's <see cref="ActivityLog"/>; calls outside a scope are not logged.
/// </summary>
public sealed record AiActivity(KnowledgeStore? Store, string? Purpose, Guid? NoteId, string? ParentId)
{
    private static readonly AsyncLocal<AiActivity?> _current = new();

    public static AiActivity? Current => _current.Value;

    /// <summary>Attributes AI calls to <paramref name="store"/>; the parent (agent call) of an enclosing scope is kept.</summary>
    public static IDisposable Begin(KnowledgeStore store, string purpose, Guid? noteId = null) =>
        Push(new AiActivity(store, purpose, noteId ?? Current?.NoteId, Current?.ParentId));

    /// <summary>Marks AI calls made from here on as caused by the logged entry <paramref name="parentId"/>.</summary>
    public static IDisposable BeginParent(string parentId) =>
        Push((Current ?? new AiActivity(null, null, null, null)) with { ParentId = parentId });

    private static IDisposable Push(AiActivity scope)
    {
        var previous = _current.Value;
        _current.Value = scope;
        return new Restore(previous);
    }

    private sealed class Restore(AiActivity? previous) : IDisposable
    {
        public void Dispose() => _current.Value = previous;
    }

    internal void Log(string name, string? model, Stopwatch sw, string? args, long? inputChars, long? inputTokens, long? outputTokens, Exception? error)
    {
        if (Store is not { } store || !store.Activity.Enabled) return;
        store.Activity.Add(new ActivityEntry
        {
            ParentId = ParentId,
            TimestampUtc = DateTime.UtcNow - sw.Elapsed,
            Kind = ActivityKinds.Ai,
            Name = $"{name}:{Purpose ?? "other"}",
            DurationMs = sw.ElapsedMilliseconds,
            Status = error is null ? "ok" : "error",
            Error = error?.Message,
            ArgsJson = args,
            ResultChars = inputChars,
            NoteIds = NoteId is { } id ? [id] : [],
            Model = model,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
        });
    }

    internal static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}

/// <summary>Logs chat-model calls made inside an <see cref="AiActivity"/> scope.</summary>
public sealed class ActivityChatClient(IChatClient inner, string? model) : DelegatingChatClient(inner)
{
    private const int MaxPromptChars = 600;

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (AiActivity.Current is not { Store: not null } scope) return await base.GetResponseAsync(messages, options, cancellationToken);
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var sw = Stopwatch.StartNew();
        try
        {
            var response = await base.GetResponseAsync(list, options, cancellationToken);
            scope.Log("chat", model, sw, Args(list, response.Text.Length), Chars(list), response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount, null);
            return response;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            scope.Log("chat", model, sw, Args(list, null), Chars(list), null, null, ex);
            throw;
        }
    }

    // Not an iterator itself, so the scope is read when the call is made rather than on the first MoveNext.
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (AiActivity.Current is not { Store: not null } scope) return base.GetStreamingResponseAsync(messages, options, cancellationToken);
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        return Stream(scope, list, options, cancellationToken);
    }

    private async IAsyncEnumerable<ChatResponseUpdate> Stream(AiActivity scope, IList<ChatMessage> messages, ChatOptions? options, [EnumeratorCancellation] CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long outputChars = 0;
        long? inputTokens = null, outputTokens = null;
        Exception? error = null;
        await using var e = base.GetStreamingResponseAsync(messages, options, ct).GetAsyncEnumerator(ct);
        try
        {
            while (true)
            {
                try
                {
                    if (!await e.MoveNextAsync()) break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    error = ex;
                    throw;
                }
                var update = e.Current;
                outputChars += update.Text.Length;
                foreach (var usage in update.Contents.OfType<UsageContent>())
                {
                    inputTokens = (inputTokens ?? 0) + usage.Details.InputTokenCount;
                    outputTokens = (outputTokens ?? 0) + usage.Details.OutputTokenCount;
                }
                yield return update;
            }
        }
        finally
        {
            scope.Log("chat", model, sw, Args(messages, outputChars), Chars(messages), inputTokens, outputTokens, error);
        }
    }

    private static long Chars(IEnumerable<ChatMessage> messages) => messages.Sum(m => (long)m.Text.Length);

    /// <summary>
    /// The last user message (the actual request, which carries the note content sent), truncated. Images and
    /// other attachments are listed by type and size only.
    /// </summary>
    private static string Args(IList<ChatMessage> messages, long? responseChars)
    {
        var prompt = messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
        var args = new Dictionary<string, object?>
        {
            ["messages"] = messages.Count,
            ["prompt"] = AiActivity.Truncate(prompt, MaxPromptChars),
            ["responseChars"] = responseChars,
        };
        var attachments = messages.SelectMany(m => m.Contents).OfType<DataContent>()
            .Select(d => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{d.MediaType} {d.Data.Length / 1024.0:0.#} KB")).ToList();
        if (attachments.Count > 0) args["attachments"] = attachments;
        return ActivityLog.SerializeArgs(args);
    }
}

/// <summary>Logs embedding calls made inside an <see cref="AiActivity"/> scope.</summary>
public sealed class ActivityEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, string? model)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (AiActivity.Current is not { Store: not null } scope) return await base.GenerateAsync(values, options, cancellationToken);
        var list = values as IList<string> ?? values.ToList();
        var chars = list.Sum(v => (long)v.Length);
        var args = ActivityLog.SerializeArgs(new Dictionary<string, object?>
        {
            ["inputs"] = list.Count,
            ["first"] = AiActivity.Truncate(list.FirstOrDefault() ?? "", 200),
        });
        var sw = Stopwatch.StartNew();
        try
        {
            var result = await base.GenerateAsync(list, options, cancellationToken);
            scope.Log("embed", model, sw, args, chars, result.Usage?.InputTokenCount, null, null);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            scope.Log("embed", model, sw, args, chars, null, null, ex);
            throw;
        }
    }
}
