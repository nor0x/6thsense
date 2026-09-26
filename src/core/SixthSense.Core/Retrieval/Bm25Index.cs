using System.Text.RegularExpressions;

namespace SixthSense.Core.Retrieval;

/// <summary>Small in-memory BM25 index — keyword recall complements vector search (names, codes, exact terms).</summary>
public sealed partial class Bm25Index
{
    private const double K1 = 1.2;
    private const double B = 0.75;

    private readonly List<(Guid Id, Dictionary<string, int> Tf, int Length)> _docs = [];
    private readonly Dictionary<string, int> _df = [];
    private double _avgLength;

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}_\-\.]*")]
    private static partial Regex TokenRegex();

    public static IEnumerable<string> Tokenize(string text) =>
        TokenRegex().Matches(text).Select(m => m.Value.ToLowerInvariant().TrimEnd('.', '-')).Where(t => t.Length > 1);

    public Bm25Index(IEnumerable<(Guid Id, string Text)> documents)
    {
        foreach (var (id, text) in documents)
        {
            var tf = Tokenize(text).GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count());
            _docs.Add((id, tf, tf.Values.Sum()));
            foreach (var term in tf.Keys) _df[term] = _df.GetValueOrDefault(term) + 1;
        }
        _avgLength = _docs.Count == 0 ? 0 : _docs.Average(d => d.Length);
    }

    public IReadOnlyList<(Guid Id, double Score)> Search(string query, int topK)
    {
        var terms = Tokenize(query).Distinct().ToList();
        if (terms.Count == 0 || _docs.Count == 0) return [];
        var n = _docs.Count;
        var idf = terms.ToDictionary(t => t, t =>
        {
            var df = _df.GetValueOrDefault(t);
            return Math.Log(1 + (n - df + 0.5) / (df + 0.5));
        });

        return _docs
            .Select(d =>
            {
                double score = 0;
                foreach (var t in terms)
                {
                    if (!d.Tf.TryGetValue(t, out var f)) continue;
                    score += idf[t] * f * (K1 + 1) / (f + K1 * (1 - B + B * d.Length / _avgLength));
                }
                return (d.Id, Score: score);
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Take(topK)
            .ToList();
    }
}
