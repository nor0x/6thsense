using System.Numerics.Tensors;

namespace SixthSense.Core.AI;

public static class VectorMath
{
    public static float Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b) =>
        a.Length != b.Length || a.Length == 0 ? 0 : TensorPrimitives.CosineSimilarity(a, b);

    public static float[] Normalize(float[] v)
    {
        var norm = TensorPrimitives.Norm(v);
        if (norm == 0) return v;
        var r = new float[v.Length];
        TensorPrimitives.Divide(v, norm, r);
        return r;
    }

    public static float[] Mean(IReadOnlyCollection<float[]> vectors)
    {
        if (vectors.Count == 0) return [];
        var sum = new float[vectors.First().Length];
        foreach (var v in vectors.Where(v => v.Length == sum.Length)) TensorPrimitives.Add(sum, v, sum);
        return Normalize(sum);
    }
}
