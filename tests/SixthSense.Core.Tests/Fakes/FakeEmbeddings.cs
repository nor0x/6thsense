using Microsoft.Extensions.AI;
using SixthSense.Core.AI;
using SixthSense.Core.Retrieval;

namespace SixthSense.Core.Tests.Fakes;

/// <summary>Deterministic bag-of-words hashing embeddings: texts sharing words are similar.</summary>
public sealed class FakeEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int Dimensions = 128;

    public static float[] Embed(string text)
    {
        var v = new float[Dimensions];
        foreach (var token in Bm25Index.Tokenize(text))
            v[(int)(StableHash(token) % Dimensions)] += 1;
        return VectorMath.Normalize(v);
    }

    // FNV-1a. string.GetHashCode is randomized per process, which made bucket collisions (and so test outcomes) vary between runs.
    private static uint StableHash(string token)
    {
        var hash = 2166136261u;
        foreach (var c in token) hash = (hash ^ c) * 16777619u;
        return hash;
    }

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(v => new Embedding<float>(Embed(v)))));

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
