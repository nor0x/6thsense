using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace SixthSense.Core.Storage;

public sealed record RawColumn(string Name, string Type);
public sealed record TableInfo(string Name, long RowCount, IReadOnlyList<RawColumn> Columns);
public sealed record RawRows(IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows, long Total, bool Truncated = false, long ElapsedMs = 0);
public sealed record RawNode(string Id, string? Name, IReadOnlyList<string> Labels, object? Data, string? CreatedUtc, string? LastUpdateUtc, int VectorCount);
public sealed record RawEdge(string Id, string From, string To, string? Name, long Cost, IReadOnlyList<string> Labels, object? Data);
public sealed record RawGraph(IReadOnlyList<RawNode> Nodes, IReadOnlyList<RawEdge> Edges);

public sealed class RawQueryException(string message) : Exception(message);

/// <summary>
/// Read-only access to the knowledge file's SQLite tables exactly as LiteGraph stores them (developer view).
/// Every connection is opened read-only with query_only on, so nothing here can write.
/// </summary>
public static partial class RawDatabase
{
    public const int MaxPageSize = 500;
    public const int MaxQueryRows = 1000;
    private const int MaxText = 20_000;

    public static List<TableInfo> ListTables(string file)
    {
        using var c = OpenReadOnly(file);
        var names = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var r = cmd.ExecuteReader();
            while (r.Read()) names.Add(r.GetString(0));
        }

        var tables = new List<TableInfo>();
        foreach (var name in names)
        {
            var columns = new List<RawColumn>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT name, type FROM pragma_table_info($t)";
                cmd.Parameters.AddWithValue("$t", name);
                using var r = cmd.ExecuteReader();
                while (r.Read()) columns.Add(new RawColumn(r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1)));
            }
            tables.Add(new TableInfo(name, Count(c, name), columns));
        }
        return tables;
    }

    /// <summary>One page of a table in rowid order; null if the table does not exist.</summary>
    public static RawRows? ReadTable(string file, string table, int offset, int limit)
    {
        using var c = OpenReadOnly(file);
        using (var check = c.CreateCommand())
        {
            check.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = $t";
            check.Parameters.AddWithValue("$t", table);
            if ((long)check.ExecuteScalar()! == 0) return null;
        }

        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT * FROM {Quote(table)} LIMIT $limit OFFSET $offset";
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, MaxPageSize));
        cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
        var (columns, rows, _) = ReadAll(cmd, MaxPageSize);
        return new RawRows(columns, rows, Count(c, table));
    }

    /// <summary>Runs a single read-only statement (SELECT / WITH / EXPLAIN / VALUES / PRAGMA).</summary>
    public static RawRows Query(string file, string sql, int maxRows = MaxQueryRows)
    {
        var statement = Validate(sql);
        using var c = OpenReadOnly(file);
        using var cmd = c.CreateCommand();
        cmd.CommandText = statement;
        var sw = Stopwatch.StartNew();
        try
        {
            var (columns, rows, truncated) = ReadAll(cmd, maxRows);
            return new RawRows(columns, rows, rows.Count, truncated, sw.ElapsedMilliseconds);
        }
        catch (SqliteException e) { throw new RawQueryException(e.Message); }
    }

    /// <summary>All nodes and edges as stored (labels and vector counts joined in), with parsed data JSON.</summary>
    public static RawGraph Graph(string file)
    {
        using var c = OpenReadOnly(file);
        var nodeLabels = new Dictionary<string, List<string>>();
        var edgeLabels = new Dictionary<string, List<string>>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT nodeguid, edgeguid, label FROM labels ORDER BY rowid";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.IsDBNull(2)) continue;
                var (map, key) = !r.IsDBNull(0) ? (nodeLabels, r.GetString(0)) : !r.IsDBNull(1) ? (edgeLabels, r.GetString(1)) : (null, "");
                if (map is null) continue;
                if (!map.TryGetValue(key, out var list)) map[key] = list = [];
                list.Add(r.GetString(2));
            }
        }

        var vectorCounts = new Dictionary<string, int>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT nodeguid, count(*) FROM vectors WHERE nodeguid IS NOT NULL GROUP BY nodeguid";
            using var r = cmd.ExecuteReader();
            while (r.Read()) vectorCounts[r.GetString(0)] = r.GetInt32(1);
        }

        var nodes = new List<RawNode>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT guid, name, data, createdutc, lastupdateutc FROM nodes ORDER BY rowid";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetString(0);
                nodes.Add(new RawNode(id, Str(r, 1), nodeLabels.GetValueOrDefault(id) ?? [], ParseJson(Str(r, 2)), Str(r, 3), Str(r, 4), vectorCounts.GetValueOrDefault(id)));
            }
        }

        var edges = new List<RawEdge>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT guid, fromguid, toguid, name, cost, data FROM edges ORDER BY rowid";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetString(0);
                edges.Add(new RawEdge(id, r.GetString(1), r.GetString(2), Str(r, 3), r.IsDBNull(4) ? 0 : r.GetInt64(4), edgeLabels.GetValueOrDefault(id) ?? [], ParseJson(Str(r, 5))));
            }
        }
        return new RawGraph(nodes, edges);
    }

    // ------------------------------------------------------------------ helpers

    private static SqliteConnection OpenReadOnly(string file)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 10,
        }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA query_only = ON";
        cmd.ExecuteNonQuery();
        return c;
    }

    private static long Count(SqliteConnection c, string table)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT count(*) FROM {Quote(table)}";
        return (long)cmd.ExecuteScalar()!;
    }

    private static string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"")}\"";

    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static object? ParseJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return System.Text.Json.JsonDocument.Parse(text).RootElement.Clone(); }
        catch (System.Text.Json.JsonException) { return text; }
    }

    private static (List<string> Columns, List<object?[]> Rows, bool Truncated) ReadAll(SqliteCommand cmd, int maxRows)
    {
        using var r = cmd.ExecuteReader();
        var columns = Enumerable.Range(0, r.FieldCount).Select(r.GetName).ToList();
        var rows = new List<object?[]>();
        var truncated = false;
        while (r.Read())
        {
            if (rows.Count >= maxRows) { truncated = true; break; }
            var row = new object?[r.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = Cell(r.GetValue(i));
            rows.Add(row);
        }
        return (columns, rows, truncated);
    }

    private static object? Cell(object value) => value switch
    {
        DBNull => null,
        string s when s.Length > MaxText => $"{s[..MaxText]}…(+{s.Length - MaxText} chars)",
        byte[] b => new Dictionary<string, object>
        {
            ["$blob"] = b.Length,
            ["floats"] = Enumerable.Range(0, Math.Min(8, b.Length / 4)).Select(i => BitConverter.ToSingle(b, i * 4)).ToArray(),
        },
        _ => value,
    };

    private static readonly string[] AllowedStarts = ["select", "with", "explain", "values", "pragma"];

    /// <summary>Allows exactly one read-only statement; the read-only connection is the real guard, this gives clear errors.</summary>
    internal static string Validate(string sql)
    {
        var code = StripLiterals(sql ?? "").Trim().TrimEnd(';').Trim();
        if (code.Length == 0) throw new RawQueryException("Empty query.");
        if (code.Contains(';')) throw new RawQueryException("Only a single statement is allowed.");
        var first = FirstWord().Match(code).Value.ToLowerInvariant();
        if (!AllowedStarts.Contains(first)) throw new RawQueryException("Only SELECT, WITH, EXPLAIN, VALUES and PRAGMA statements are allowed.");
        if (Forbidden().IsMatch(code)) throw new RawQueryException("ATTACH, DETACH and load_extension are not allowed.");
        if (first == "pragma" && (code.Contains('=') || code.Contains("query_only", StringComparison.OrdinalIgnoreCase) || code.Contains("writable_schema", StringComparison.OrdinalIgnoreCase)))
            throw new RawQueryException("Only read-only PRAGMAs are allowed.");
        return sql!.Trim().TrimEnd(';');
    }

    /// <summary>Blanks out comments and quoted strings/identifiers so keyword checks only see code.</summary>
    private static string StripLiterals(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        for (var i = 0; i < sql.Length; i++)
        {
            var ch = sql[i];
            if (ch == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n') i++;
                sb.Append(' ');
            }
            else if (ch == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + 1;
                sb.Append(' ');
            }
            else if (ch is '\'' or '"' or '`' or '[')
            {
                var close = ch == '[' ? ']' : ch;
                for (i++; i < sql.Length; i++)
                {
                    if (sql[i] != close) continue;
                    if (close != ']' && i + 1 < sql.Length && sql[i + 1] == close) { i++; continue; } // doubled quote
                    break;
                }
                sb.Append(ch == '\'' ? "''" : "x");
            }
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"^\w+")]
    private static partial Regex FirstWord();

    [GeneratedRegex(@"\b(attach|detach|load_extension)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Forbidden();
}
