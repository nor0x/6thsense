using System.ClientModel;
using Anthropic;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OllamaSharp;
using OpenAI;

namespace SixthSense.Core.AI;

public enum AiProvider
{
    None,
    OpenAI,
    Anthropic,
    AzureFoundry,
    OpenRouter,
    Ollama,
}

public sealed class AiEndpointOptions
{
    public AiProvider Provider { get; set; } = AiProvider.None;
    public string? Model { get; set; }
    public string? Endpoint { get; set; }
    public string? ApiKey { get; set; }
}

public sealed class AiOptions
{
    public AiEndpointOptions Chat { get; set; } = new();
    public AiEndpointOptions Embeddings { get; set; } = new();
}

/// <summary>
/// The configured chat model and embedding generator. Either can be absent; SixthSense degrades
/// gracefully (no embeddings → keyword search only, no chat → no entity extraction / topic naming).
/// </summary>
public sealed class AiServices
{
    public IChatClient? Chat { get; }
    public IEmbeddingGenerator<string, Embedding<float>>? Embeddings { get; }
    public string? ChatModel { get; }
    public string? EmbeddingModel { get; }

    public AiServices(IChatClient? chat, string? chatModel, IEmbeddingGenerator<string, Embedding<float>>? embeddings, string? embeddingModel)
    {
        Chat = chat;
        ChatModel = chatModel;
        Embeddings = embeddings;
        EmbeddingModel = embeddingModel;
    }

    public static AiServices Create(IOptions<AiOptions> options, ILogger<AiServices> logger)
    {
        var o = options.Value;
        IChatClient? chat = null;
        IEmbeddingGenerator<string, Embedding<float>>? embeddings = null;
        try { chat = CreateChat(o.Chat); }
        catch (Exception ex) { logger.LogError(ex, "Could not create chat client for {Provider}", o.Chat.Provider); }
        try { embeddings = CreateEmbeddings(o.Embeddings); }
        catch (Exception ex) { logger.LogError(ex, "Could not create embedding generator for {Provider}", o.Embeddings.Provider); }

        logger.LogInformation("AI chat: {ChatProvider} {ChatModel}; embeddings: {EmbProvider} {EmbModel}",
            chat is null ? "disabled" : o.Chat.Provider, o.Chat.Model, embeddings is null ? "disabled" : o.Embeddings.Provider, o.Embeddings.Model);
        // Every call is logged to the activity of the knowledge it was made for (see AiActivity).
        if (chat is not null) chat = new ActivityChatClient(chat, $"{o.Chat.Provider}:{o.Chat.Model}");
        if (embeddings is not null) embeddings = new ActivityEmbeddingGenerator(embeddings, $"{o.Embeddings.Provider}:{o.Embeddings.Model}");
        return new AiServices(chat, chat is null ? null : o.Chat.Model, embeddings, embeddings is null ? null : $"{o.Embeddings.Provider}:{o.Embeddings.Model}");
    }

    public static IChatClient? CreateChat(AiEndpointOptions o)
    {
        if (o.Provider == AiProvider.None || string.IsNullOrWhiteSpace(o.Model)) return null;
        return o.Provider switch
        {
            AiProvider.Anthropic => new AnthropicClient { ApiKey = Require(o.ApiKey, "Anthropic API key") }.AsIChatClient(o.Model),
            AiProvider.Ollama => new OllamaApiClient(new Uri(o.Endpoint ?? "http://localhost:11434"), o.Model),
            _ => OpenAiCompatible(o).GetChatClient(o.Model).AsIChatClient(),
        };
    }

    public static IEmbeddingGenerator<string, Embedding<float>>? CreateEmbeddings(AiEndpointOptions o)
    {
        if (o.Provider == AiProvider.None || string.IsNullOrWhiteSpace(o.Model)) return null;
        return o.Provider switch
        {
            AiProvider.Anthropic => throw new NotSupportedException("Anthropic does not offer an embeddings API; configure OpenAI, Azure Foundry, OpenRouter or Ollama for embeddings."),
            AiProvider.Ollama => new OllamaApiClient(new Uri(o.Endpoint ?? "http://localhost:11434"), o.Model),
            _ => OpenAiCompatible(o).GetEmbeddingClient(o.Model).AsIEmbeddingGenerator(),
        };
    }

    /// <summary>OpenAI, OpenRouter and Azure AI Foundry (v1 endpoint) all speak the OpenAI protocol.</summary>
    private static OpenAIClient OpenAiCompatible(AiEndpointOptions o)
    {
        var endpoint = o.Provider switch
        {
            AiProvider.OpenRouter => o.Endpoint ?? "https://openrouter.ai/api/v1",
            AiProvider.AzureFoundry => NormalizeFoundry(Require(o.Endpoint, "Azure Foundry endpoint")),
            _ => o.Endpoint,
        };
        var clientOptions = new OpenAIClientOptions();
        if (endpoint is not null) clientOptions.Endpoint = new Uri(endpoint);
        return new OpenAIClient(new ApiKeyCredential(Require(o.ApiKey, $"{o.Provider} API key")), clientOptions);
    }

    private static string NormalizeFoundry(string endpoint)
    {
        var e = endpoint.TrimEnd('/');
        return e.EndsWith("/openai/v1", StringComparison.OrdinalIgnoreCase) ? e + "/" : e + "/openai/v1/";
    }

    private static string Require(string? value, string what) =>
        string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException($"{what} is not configured.") : value;
}
