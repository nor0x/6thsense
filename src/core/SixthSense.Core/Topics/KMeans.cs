using SixthSense.Core.AI;

namespace SixthSense.Core.Topics;

/// <summary>Deterministic spherical k-means (cosine) with k-means++ seeding.</summary>
public static class KMeans
{
    public static List<List<int>> Cluster(IReadOnlyList<float[]> vectors, int k, int iterations = 30, int seed = 42)
    {
        var n = vectors.Count;
        if (n == 0) return [];
        k = Math.Clamp(k, 1, n);
        var random = new Random(seed);

        // k-means++ seeding on cosine distance
        var centroids = new List<float[]> { vectors[random.Next(n)] };
        while (centroids.Count < k)
        {
            var dist = vectors.Select(v => centroids.Min(c => 1 - VectorMath.Cosine(v, c))).Select(d => Math.Max(0, d) * Math.Max(0, d)).ToArray();
            var sum = dist.Sum();
            if (sum <= 0) break;
            var target = random.NextDouble() * sum;
            var idx = 0;
            for (var acc = 0.0; idx < n - 1; idx++)
            {
                acc += dist[idx];
                if (acc >= target) break;
            }
            centroids.Add(vectors[idx]);
        }

        var assignment = new int[n];
        for (var iter = 0; iter < iterations; iter++)
        {
            var changed = false;
            for (var i = 0; i < n; i++)
            {
                var best = 0;
                var bestScore = float.MinValue;
                for (var c = 0; c < centroids.Count; c++)
                {
                    var score = VectorMath.Cosine(vectors[i], centroids[c]);
                    if (score > bestScore) { bestScore = score; best = c; }
                }
                if (assignment[i] != best || iter == 0) { changed |= assignment[i] != best; assignment[i] = best; }
            }
            for (var c = 0; c < centroids.Count; c++)
            {
                var members = Enumerable.Range(0, n).Where(i => assignment[i] == c).Select(i => vectors[i]).ToList();
                if (members.Count > 0) centroids[c] = VectorMath.Mean(members);
            }
            if (!changed && iter > 0) break;
        }

        return Enumerable.Range(0, centroids.Count)
            .Select(c => Enumerable.Range(0, n).Where(i => assignment[i] == c).ToList())
            .ToList();
    }
}
