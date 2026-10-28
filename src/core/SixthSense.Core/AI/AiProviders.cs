using System.ClientModel;
using Anthropic;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
    /// <summary>Embeddings only: the built-in EmbeddingGemma model, run in-process (see <see cref="LocalEmbeddingGenerator"/>).</summary>
    Local,
}

public class AiEndpointOptions
{
    public AiProvider Provider { get; set; } = AiProvider.None;
    public string? Model { get; set; }
    public string? Endpoint { get; set; }
    public string? ApiKey { get; set; }
}

/// <summary>
/// The model that describes images (photos, screenshots, scanned pages, figures in documents). Without a provider
/// of its own, the chat model is used; all supported chat providers accept images.
/// </summary>
public sealed class VisionOptions : AiEndpointOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>At most this many images are described per file (the first ones, in document order).</summary>
    public int MaxImagesPerFile { get; set; } = 20;
    /// <summary>Smaller images (width × height in pixels) are skipped: icons, bullets, decorations.</summary>
    public int MinImageArea { get; set; } = 40_000;
    /// <summary>Larger images are re-encoded as JPEG, and skipped if they are still too large for the provider.</summary>
    public long MaxImageBytes { get; set; } = 4_000_000;
}

public sealed class AiOptions
{
    public AiEndpointOptions Chat { get; set; } = new();
    public AiEndpointOptions Embeddings { get; set; } = new();
    public VisionOptions Vision { get; set; } = new();
}

/// <summary>
/// The configured chat model, embedding generator and vision model. Any can be absent; SixthSense degrades
/// gracefully (no embeddings → keyword search only, no chat → no entity extraction / topic naming,
/// no vision → images and scans are filed by name until a vision model is configured). Locally, embeddings without
/// an API key use the built-in model instead.
/// </summary>
public sealed class AiServices
{
    public IChatClient? Chat { get; }
    public IEmbeddingGenerator<string, Embedding<float>>? Embeddings { get; }
    public string? ChatModel { get; }
    public string? EmbeddingModel { get; }
    public IChatClient? Vision { get; }
    public string? VisionModel { get; }
    public VisionOptions VisionSettings { get; }

    public AiServices(IChatClient? chat, string? chatModel, IEmbeddingGenerator<string, Embedding<float>>? embeddings, string? embeddingModel,
        IChatClient? vision = null, string? visionModel = null, VisionOptions? visionSettings = null)
    {
        Chat = chat;
        ChatModel = chatModel;
        Embeddings = embeddings;
        EmbeddingModel = embeddingModel;
        Vision = vision;
        VisionModel = vision is null ? null : visionModel;
        VisionSettings = visionSettings ?? new VisionOptions();
    }

    /// <summary>
    /// Embeds a search query. Null without embeddings, or while the built-in model is still being downloaded: searches
    /// don't wait minutes for it and use keywords only meanwhile.
    /// </summary>
    public async Task<float[]?> EmbedQueryAsync(string query, CancellationToken ct = default)
    {
        if (Embeddings is not { } emb) return null;
        var builtIn = emb.GetService<LocalEmbeddingGenerator>();
        if (builtIn is { IsReady: false }) return null;
        // Only the built-in model distinguishes queries; other providers get no unknown options.
        return (await emb.GenerateVectorAsync(query, builtIn is null ? null : LocalEmbeddingGenerator.QueryOptions, ct)).ToArray();
    }

    /// <param name="local">Local mode (serve, mcp, reindex): embeddings fall back to the built-in model.</param>
    public static AiServices Create(IOptions<AiOptions> options, ILogger<AiServices> logger, bool local = false)
    {
        var o = options.Value;
        IChatClient? chat = null, vision = null;
        IEmbeddingGenerator<string, Embedding<float>>? embeddings = null;
        try { chat = CreateChat(o.Chat); }
        catch (Exception ex) { logger.LogError(ex, "Could not create chat client for {Provider}", o.Chat.Provider); }
        var emb = EffectiveEmbeddings(o.Embeddings, local);
        if (emb != o.Embeddings)
            logger.LogInformation("No API key for {Provider} embeddings, using the built-in {Model} model", o.Embeddings.Provider, emb.Model);
        try { embeddings = CreateEmbeddings(emb, logger); }
        catch (Exception ex) { logger.LogError(ex, "Could not create embedding generator for {Provider}", emb.Provider); }
        var ownVision = o.Vision.Enabled && o.Vision.Provider != AiProvider.None;
        try { if (ownVision) vision = CreateChat(o.Vision); }
        catch (Exception ex) { logger.LogError(ex, "Could not create vision client for {Provider}", o.Vision.Provider); }

        // Every call is logged to the activity of the knowledge it was made for (see AiActivity).
        if (chat is not null) chat = new ActivityChatClient(chat, $"{o.Chat.Provider}:{o.Chat.Model}");
        if (embeddings is not null) embeddings = new ActivityEmbeddingGenerator(embeddings, $"{emb.Provider}:{emb.Model}");
        if (vision is not null) vision = new ActivityChatClient(vision, $"{o.Vision.Provider}:{o.Vision.Model}");
        else if (!ownVision && o.Vision.Enabled) vision = chat;
        var (visionProvider, visionModel) = ownVision ? (o.Vision.Provider, o.Vision.Model) : (o.Chat.Provider, o.Chat.Model);

        logger.LogInformation("AI chat: {ChatProvider} {ChatModel}; embeddings: {EmbProvider} {EmbModel}; vision: {VisionProvider} {VisionModel}",
            chat is null ? "disabled" : o.Chat.Provider, o.Chat.Model, embeddings is null ? "disabled" : emb.Provider, emb.Model,
            vision is null ? "disabled" : visionProvider, visionModel);
        return new AiServices(chat, chat is null ? null : o.Chat.Model, embeddings, embeddings is null ? null : $"{emb.Provider}:{emb.Model}",
            vision, $"{visionProvider}:{visionModel}", o.Vision);
    }

    /// <summary>
    /// The embeddings to use: as configured, or locally the built-in model when the configured provider needs an API key
    /// and has none (the default OpenAI settings without a key). Provider None switches embeddings off everywhere.
    /// </summary>
    internal static AiEndpointOptions EffectiveEmbeddings(AiEndpointOptions o, bool local)
    {
        if (o.Provider == AiProvider.Local && string.IsNullOrWhiteSpace(o.Model))
            return new AiEndpointOptions { Provider = AiProvider.Local, Model = LocalModel.Default.Name, Endpoint = o.Endpoint };
        var needsKey = o.Provider is AiProvider.OpenAI or AiProvider.AzureFoundry or AiProvider.OpenRouter or AiProvider.Anthropic;
        if (!local || !needsKey || !string.IsNullOrWhiteSpace(o.ApiKey)) return o;
        return new AiEndpointOptions { Provider = AiProvider.Local, Model = LocalModel.Default.Name };
    }

    public static IChatClient? CreateChat(AiEndpointOptions o)
    {
        if (o.Provider == AiProvider.None || string.IsNullOrWhiteSpace(o.Model)) return null;
        return o.Provider switch
        {
            AiProvider.Local => throw new NotSupportedException("The Local provider only offers embeddings; configure another provider for chat and vision."),
            AiProvider.Anthropic => new AnthropicClient { ApiKey = Require(o.ApiKey, "Anthropic API key") }.AsIChatClient(o.Model),
            AiProvider.Ollama => new OllamaApiClient(new Uri(o.Endpoint ?? "http://localhost:11434"), o.Model),
            _ => OpenAiCompatible(o).GetChatClient(o.Model).AsIChatClient(),
        };
    }

    public static IEmbeddingGenerator<string, Embedding<float>>? CreateEmbeddings(AiEndpointOptions o, ILogger? logger = null)
    {
        if (o.Provider == AiProvider.Local) return CreateLocal(o, logger);
        if (o.Provider == AiProvider.None || string.IsNullOrWhiteSpace(o.Model)) return null;
        return o.Provider switch
        {
            AiProvider.Anthropic => throw new NotSupportedException("Anthropic does not offer an embeddings API; configure OpenAI, Azure Foundry, OpenRouter or Ollama for embeddings."),
            AiProvider.Ollama => new OllamaApiClient(new Uri(o.Endpoint ?? "http://localhost:11434"), o.Model),
            _ => OpenAiCompatible(o).GetEmbeddingClient(o.Model).AsIEmbeddingGenerator(),
        };
    }

    private static LocalEmbeddingGenerator CreateLocal(AiEndpointOptions o, ILogger? logger)
    {
        var model = LocalModel.Find(o.Model)
            ?? throw new NotSupportedException($"The Local provider runs {string.Join(" or ", LocalModel.All.Select(m => m.Name))}, not {o.Model}.");
        return new LocalEmbeddingGenerator(new LocalModelSource(model, o.Endpoint), logger ?? NullLogger.Instance);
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
