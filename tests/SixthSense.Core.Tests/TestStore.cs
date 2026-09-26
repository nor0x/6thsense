using SixthSense.Core.Storage;

namespace SixthSense.Core.Tests;

public sealed class TestStore : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sixthsense-tests", Guid.NewGuid().ToString("n"));
    public KnowledgeStore Store { get; private set; } = null!;

    public static async Task<TestStore> CreateAsync()
    {
        var t = new TestStore();
        t.Store = await KnowledgeStore.OpenAsync(Path.Combine(t._dir, "k.db"));
        return t;
    }

    public async ValueTask DisposeAsync()
    {
        await Store.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }
}
