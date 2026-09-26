using Microsoft.Data.Sqlite;

namespace SixthSense.Core.Storage;

public sealed record BlobInfo(Guid NoteId, string FileName, string ContentType, long Size, string Sha256, DateTime ModifiedUtc);

/// <summary>
/// Original bytes of imported files, kept in their own table inside the knowledge file so the file stays the
/// single source of truth (the desktop folder is a materialized view of it). LiteGraph never touches this table.
/// </summary>
internal sealed class BlobStore
{
    private const string Table = "sixthsense_blobs";
    private readonly string _connectionString;

    public BlobStore(string file)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = file, Pooling = false, DefaultTimeout = 30 }.ToString();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"CREATE TABLE IF NOT EXISTS {Table} (note_id TEXT PRIMARY KEY, file_name TEXT NOT NULL, content_type TEXT NOT NULL, size INTEGER NOT NULL, sha256 TEXT NOT NULL, modified_utc TEXT NOT NULL, data BLOB NOT NULL)";
        cmd.ExecuteNonQuery();
    }

    public void Put(BlobInfo info, byte[] data)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"INSERT OR REPLACE INTO {Table} (note_id, file_name, content_type, size, sha256, modified_utc, data) VALUES ($id, $name, $type, $size, $sha, $modified, $data)";
        cmd.Parameters.AddWithValue("$id", Key(info.NoteId));
        cmd.Parameters.AddWithValue("$name", info.FileName);
        cmd.Parameters.AddWithValue("$type", info.ContentType);
        cmd.Parameters.AddWithValue("$size", info.Size);
        cmd.Parameters.AddWithValue("$sha", info.Sha256);
        cmd.Parameters.AddWithValue("$modified", info.ModifiedUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$data", data);
        cmd.ExecuteNonQuery();
    }

    public (BlobInfo Info, byte[] Data)? Get(Guid noteId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT file_name, content_type, size, sha256, modified_utc, data FROM {Table} WHERE note_id = $id";
        cmd.Parameters.AddWithValue("$id", Key(noteId));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var info = new BlobInfo(noteId, r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetString(3),
            DateTime.Parse(r.GetString(4), null, System.Globalization.DateTimeStyles.RoundtripKind));
        return (info, (byte[])r["data"]);
    }

    public void Delete(Guid noteId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"DELETE FROM {Table} WHERE note_id = $id";
        cmd.Parameters.AddWithValue("$id", Key(noteId));
        cmd.ExecuteNonQuery();
    }

    private static string Key(Guid id) => id.ToString("D");

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }
}
