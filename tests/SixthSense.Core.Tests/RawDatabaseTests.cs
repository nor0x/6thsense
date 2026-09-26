using SixthSense.Core.Model;
using SixthSense.Core.Storage;

namespace SixthSense.Core.Tests;

public class RawDatabaseTests
{
    [Fact]
    public async Task Lists_and_pages_litegraph_tables()
    {
        await using var t = await TestStore.CreateAsync();
        var note = await t.Store.CreateNoteAsync(new NoteInput("Raw", "body"));

        var tables = RawDatabase.ListTables(t.Store.FilePath);
        Assert.Contains(tables, x => x.Name == "nodes" && x.RowCount == 1 && x.Columns.Any(c => c.Name == "data"));
        Assert.Contains(tables, x => x.Name == "edges");

        var rows = RawDatabase.ReadTable(t.Store.FilePath, "nodes", 0, 10)!;
        Assert.Equal(1, rows.Total);
        Assert.Equal(note.Id.ToString(), rows.Rows[0][rows.Columns.ToList().IndexOf("guid")]);
        Assert.Null(RawDatabase.ReadTable(t.Store.FilePath, "nope", 0, 10));
    }

    [Fact]
    public async Task Query_is_read_only_and_single_statement()
    {
        await using var t = await TestStore.CreateAsync();
        await t.Store.CreateNoteAsync(new NoteInput("Raw", "body"));
        var file = t.Store.FilePath;

        Assert.Equal(1L, RawDatabase.Query(file, "SELECT count(*) FROM nodes;").Rows[0][0]);
        Assert.Single(RawDatabase.Query(file, "select ';' as semi -- ; trailing comment").Rows);
        Assert.NotEmpty(RawDatabase.Query(file, "PRAGMA table_info(nodes)").Rows);

        Assert.Throws<RawQueryException>(() => RawDatabase.Query(file, "DELETE FROM nodes"));
        Assert.Throws<RawQueryException>(() => RawDatabase.Query(file, "ATTACH 'x.db' AS y"));
        Assert.Throws<RawQueryException>(() => RawDatabase.Query(file, "SELECT 1; DELETE FROM nodes"));
        Assert.Throws<RawQueryException>(() => RawDatabase.Query(file, "PRAGMA query_only = OFF"));
        Assert.Throws<RawQueryException>(() => RawDatabase.Query(file, "SELECT * FROM missing_table"));
        Assert.Equal(1L, RawDatabase.Query(file, "SELECT count(*) FROM nodes").Rows[0][0]);
    }

    [Fact]
    public async Task Graph_returns_nodes_and_edges_with_labels()
    {
        await using var t = await TestStore.CreateAsync();
        var note = await t.Store.CreateNoteAsync(new NoteInput("Raw", "body"));
        await t.Store.ReplaceChunksAsync(note.Id, [(new ChunkData { Text = "body" }, [1f, 0f])], "test");

        var g = RawDatabase.Graph(t.Store.FilePath);
        Assert.Contains(g.Nodes, n => n.Id == note.Id.ToString() && n.Labels.Contains(Labels.Note));
        var chunk = Assert.Single(g.Nodes, n => n.Labels.Contains(Labels.Chunk));
        Assert.Equal(1, chunk.VectorCount);
        Assert.Contains(g.Edges, e => e.Name == Rel.PartOf && e.From == chunk.Id && e.To == note.Id.ToString());
    }
}
