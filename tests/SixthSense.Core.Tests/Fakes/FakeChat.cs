using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace SixthSense.Core.Tests.Fakes;

/// <summary>Returns a canned response chosen by the caller based on the prompt; records every call.</summary>
public sealed class FakeChat(Func<string, string> respond) : IChatClient
{
    public List<IReadOnlyList<ChatMessage>> Calls { get; } = [];

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        Calls.Add(list);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, respond(Prompt(list)))));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        Calls.Add(list);
        var text = respond(Prompt(list));
        for (var i = 0; i < text.Length; i += 7)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, text.Substring(i, Math.Min(7, text.Length - i)));
        }
    }

    private static string Prompt(IEnumerable<ChatMessage> messages) => string.Join("\n", messages.Select(m => m.Text));

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
