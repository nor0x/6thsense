using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SixthSense.Core.AI;
using SixthSense.Core.Tests.Fakes;

namespace SixthSense.Core.Tests;

public class LocalEmbeddingsTests
{
    [Fact]
    public void Local_mode_without_an_api_key_uses_the_built_in_model()
    {
        var configured = new AiEndpointOptions { Provider = AiProvider.OpenAI, Model = "text-embedding-3-large", ApiKey = "" };

        var effective = AiServices.EffectiveEmbeddings(configured, local: true);

        Assert.Equal(AiProvider.Local, effective.Provider);
        Assert.Equal("embeddinggemma-2", effective.Model);
    }

    [Fact]
    public void Configured_embeddings_are_kept()
    {
        var withKey = new AiEndpointOptions { Provider = AiProvider.OpenAI, Model = "text-embedding-3-large", ApiKey = "sk-test" };
        var ollama = new AiEndpointOptions { Provider = AiProvider.Ollama, Model = "embeddinggemma" };
        var off = new AiEndpointOptions { Provider = AiProvider.None };

        Assert.Same(withKey, AiServices.EffectiveEmbeddings(withKey, local: true));
        Assert.Same(ollama, AiServices.EffectiveEmbeddings(ollama, local: true));
        Assert.Same(off, AiServices.EffectiveEmbeddings(off, local: true));
    }

    [Fact]
    public void Hosted_mode_never_falls_back()
    {
        var configured = new AiEndpointOptions { Provider = AiProvider.OpenAI, Model = "text-embedding-3-large", ApiKey = "" };

        Assert.Same(configured, AiServices.EffectiveEmbeddings(configured, local: false));
    }

    [Fact]
    public void Local_provider_defaults_its_model()
    {
        var effective = AiServices.EffectiveEmbeddings(new AiEndpointOptions { Provider = AiProvider.Local, Endpoint = "D:/models" }, local: false);

        Assert.Equal("embeddinggemma-2", effective.Model);
        Assert.Equal("D:/models", effective.Endpoint);
    }

    [Fact]
    public void Local_provider_runs_only_embeddinggemma()
    {
        Assert.Same(LocalModel.EmbeddingGemma2, LocalModel.Find(null));
        Assert.Same(LocalModel.EmbeddingGemma2, LocalModel.Find("EmbeddingGemma-2"));
        Assert.Same(LocalModel.EmbeddingGemma, LocalModel.Find("embeddinggemma-300m"));
        Assert.Null(LocalModel.Find("nomic-embed-text"));

        Assert.Throws<NotSupportedException>(() => AiServices.CreateEmbeddings(new AiEndpointOptions { Provider = AiProvider.Local, Model = "nomic-embed-text" }));
        Assert.Throws<NotSupportedException>(() => AiServices.CreateChat(new AiEndpointOptions { Provider = AiProvider.Local, Model = "embeddinggemma-2" }));
    }

    [Fact]
    public void Queries_and_documents_get_their_task_prompts()
    {
        Assert.True(LocalEmbeddingGenerator.IsQuery(LocalEmbeddingGenerator.QueryOptions));
        Assert.False(LocalEmbeddingGenerator.IsQuery(null));
        Assert.False(LocalEmbeddingGenerator.IsQuery(new EmbeddingGenerationOptions()));

        Assert.Equal("task: search result | query: sourdough starter", LocalEmbeddingGenerator.Prompt("sourdough starter", query: true));
        Assert.Equal("title: none | text: Feed it daily.", LocalEmbeddingGenerator.Prompt("Feed it daily.", query: false));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("https://mirror.example.com/embeddinggemma", false)]
    [InlineData("http://localhost:8000/models", false)]
    [InlineData("models/embeddinggemma", true)]
    [InlineData("file:///tmp/embeddinggemma", true)]
    public void Endpoint_is_a_folder_unless_it_is_a_web_address(string? endpoint, bool folder)
    {
        Assert.Equal(folder, LocalModelSource.Folder(endpoint) is not null);
    }

    [Fact]
    public async Task Searches_skip_vectors_while_the_built_in_model_is_not_loaded()
    {
        // An empty folder: loading fails, so the model never becomes ready.
        var dir = Directory.CreateTempSubdirectory("sixthsense-model-").FullName;
        try
        {
            using var local = new LocalEmbeddingGenerator(new LocalModelSource(LocalModel.Default, dir, dir), NullLogger.Instance);
            var ai = new AiServices(null, null, new ActivityEmbeddingGenerator(local, "Local:embeddinggemma-2"), "Local:embeddinggemma-2");

            Assert.Null(await ai.EmbedQueryAsync("sourdough starter"));
            Assert.False(local.IsReady);
            await Assert.ThrowsAsync<FileNotFoundException>(() => local.GenerateAsync(["Feed it daily."]));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Other_providers_embed_queries_as_before()
    {
        var ai = new AiServices(null, null, new FakeEmbeddings(), "Fake:bow");

        Assert.Equal(FakeEmbeddings.Embed("sourdough starter"), await ai.EmbedQueryAsync("sourdough starter"));
    }

    /// <summary>
    /// Downloads the real model (~310 MB, once, to ~/.sixthsense/models) and embeds with it. Runs only with
    /// SIXTHSENSE_TEST_LOCAL_EMBEDDINGS=1.
    /// </summary>
    [LocalModelTheory]
    [InlineData("embeddinggemma-2")]
    [InlineData("embeddinggemma-300m")]
    public async Task Built_in_model_finds_related_text(string model)
    {
        using var local = new LocalEmbeddingGenerator(new LocalModelSource(LocalModel.Find(model)!, null), NullLogger.Instance);

        var docs = await local.GenerateAsync([
            "To keep a sourdough starter alive, feed it flour and water every day.",
            "The quarterly report shows revenue grew in the European market.",
        ]);
        var query = await local.GenerateAsync(["how do I look after my bread culture"], LocalEmbeddingGenerator.QueryOptions);

        Assert.True(local.IsReady);
        Assert.All(docs, d => Assert.Equal(768, d.Vector.Length));
        var related = VectorMath.Cosine(query[0].Vector.Span, docs[0].Vector.Span);
        var unrelated = VectorMath.Cosine(query[0].Vector.Span, docs[1].Vector.Span);
        Assert.True(related > unrelated + 0.1f, $"related {related}, unrelated {unrelated}");
    }

    /// <summary>
    /// Expected ids from the models' tokenizer.json with Hugging Face tokenizers (pinned revisions); both versions
    /// tokenize these the same.
    /// </summary>
    [LocalModelTheory]
    [InlineData("embeddinggemma-2")]
    [InlineData("embeddinggemma-300m")]
    public async Task Built_in_tokenizer_matches_the_reference(string model)
    {
        using var local = new LocalEmbeddingGenerator(new LocalModelSource(LocalModel.Find(model)!, null), NullLogger.Instance);

        Assert.Equal(
            new long[] { 2, 3250, 236787, 7293, 1109, 1816, 236787, 31574, 506, 178851, 32013, 6376, 2192, 236743, 236770, 236771, 236771, 549, 18763, 236764, 236743, 236770, 236771, 236771, 549, 1813, 236761, 1 },
            await local.EncodeAsync("title: none | text: Feed the sourdough starter daily — 100 g flour, 100 g water."));
        Assert.Equal(
            new long[] { 2, 8071, 236787, 3927, 1354, 1109, 7609, 236787, 33038, 517, 12771, 24827, 6838, 84231, 131754, 654, 554, 236881, 236743, 247167, 1 },
            await local.EncodeAsync("task: search result | query: Wie füttere ich meinen Sauerteig? 🍞"));
        Assert.Equal(
            new long[] { 2, 2063, 1138, 236769, 236746, 236764, 518, 1473, 107, 140, 2060, 496, 900, 518, 138, 236865, 2324, 1 },
            await local.EncodeAsync("def add(a, b):\n    return a + b  # sum"));
    }

    private sealed class LocalModelTheoryAttribute : TheoryAttribute
    {
        public LocalModelTheoryAttribute()
        {
            if (Environment.GetEnvironmentVariable("SIXTHSENSE_TEST_LOCAL_EMBEDDINGS") != "1")
                Skip = "Set SIXTHSENSE_TEST_LOCAL_EMBEDDINGS=1 to download and run the built-in embedding models.";
        }
    }
}
