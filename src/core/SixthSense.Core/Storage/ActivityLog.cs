using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SixthSense.Core.Storage;

public sealed class ActivityOptions
{
    /// <summary>Record agent calls (MCP, API keys) and calls to the AI provider in the knowledge file.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Entries older than this are deleted.</summary>
    public int RetentionDays { get; set; } = 90;

    /// <summary>Only the newest entries are kept beyond this count.</summary>
    public int MaxEntries { get; set; } = 50_000;
}

public static class ActivityKinds
{
    /// <summary>An MCP tool call by an agent.</summary>
    public const string Mcp = "mcp";
    /// <summary>A REST call authenticated with an API key.</summary>
    public const string Api = "api";
    /// <summary>A call SixthSense made to the configured AI provider (chat model or embeddings).</summary>
    public const string Ai = "ai";
}

/// <summary>One logged call. <see cref="ArgsJson"/> holds redacted / truncated arguments, never full payloads.</summary>
public sealed record ActivityEntry
{
    public long Seq { get; init; }
    public string Id { get; init; } = Guid.NewGuid().ToString("n");
    public string? ParentId { get; init; }
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public required string Kind { get; init; }
    public required string Name { get; init; }
    public string? Client { get; init; }
    public string? Transport { get; init; }
    public string? KeyId { get; init; }
    public string? KeyLabel { get; init; }
    public long DurationMs { get; init; }
    public string Status { get; init; } = "ok";
    public string? Error { get; init; }
    public string? ArgsJson { get; init; }
    public long? ResultChars { get; init; }
    public string? ResultPreview { get; init; }
    public IReadOnlyList<Guid> NoteIds { get; init; } = [];
    public string? Model { get; init; }
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public int ChildCount { get; init; }
}

/// <param name="Kind">Filter by kind; null lists top-level entries of every kind (AI calls caused by an agent call are its children).</param>
/// <param name="Before">Paging cursor: only entries with a smaller <see cref="ActivityEntry.Seq"/>.</param>
public sealed record ActivityQuery(string? Kind = null, string? Client = null, string? Text = null, long? Before = null, int Limit = 50);

public sealed record ActivityPage(IReadOnlyList<ActivityEntry> Items, long? Next);

public sealed record ActivityCount(string Name, int Count, DateTime LastUtc);

public sealed record ActivitySummary(
    DateTime SinceUtc,
    int AgentCalls,
    int AiCalls,
    int Errors,
    long AiInputTokens,
    long AiOutputTokens,
    int NotesAccessed,
    IReadOnlyList<ActivityCount> Clients,
    IReadOnlyList<ActivityCount> Tools);

/// <summary>
/// What agents and AI providers did with this knowledge, kept in its own table inside the knowledge file (like
/// <see cref="BlobStore"/>), so the stdio MCP server and the web app share one log. Writing never throws.
/// </summary>
public sealed class ActivityLog
{
    private const string Table = "sixthsense_activity";
    private const int PruneEvery = 100;
    public const int MaxLimit = 200;

    private const string Columns =
        "rowid, id, parent_id, ts_utc, kind, name, client, transport, key_id, key_label, duration_ms, status, error, args_json, " +
        "result_chars, result_preview, note_ids, model, input_tokens, output_tokens";

    private readonly string _connectionString;
    private readonly ActivityOptions _options;
    private int _writes;

    public ActivityLog(string file, ActivityOptions? options = null)
    {
        _options = options ?? new ActivityOptions();
        _connectionString = new SqliteConnectionStringBuilder { DataSource = file, Pooling = false, DefaultTimeout = 30 }.ToString();
        using var c = Open();
        Execute(c, $"""
            CREATE TABLE IF NOT EXISTS {Table} (
              id TEXT PRIMARY KEY, parent_id TEXT, ts_utc TEXT NOT NULL, kind TEXT NOT NULL, name TEXT NOT NULL,
              client TEXT, transport TEXT, key_id TEXT, key_label TEXT, duration_ms INTEGER NOT NULL, status TEXT NOT NULL, error TEXT,
              args_json TEXT, result_chars INTEGER, result_preview TEXT, note_ids TEXT, model TEXT, input_tokens INTEGER, output_tokens INTEGER);
            CREATE INDEX IF NOT EXISTS ix_{Table}_ts ON {Table} (ts_utc);
            CREATE INDEX IF NOT EXISTS ix_{Table}_parent ON {Table} (parent_id);
            """);
    }

    public bool Enabled => _options.Enabled;

    /// <summary>For <see cref="ActivityEntry.ArgsJson"/>: readable (no \u escapes), as it is shown to the user as text.</summary>
    public static readonly JsonSerializerOptions ArgsJsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string SerializeArgs(object value) => JsonSerializer.Serialize(value, ArgsJsonOptions);

    /// <summary>Records an entry. Failures are swallowed: logging must never break the call being logged.</summary>
    public void Add(ActivityEntry e)
    {
        if (!_options.Enabled) return;
        try
        {
            using var c = Open();
            Execute(c, $"""
                INSERT OR REPLACE INTO {Table} (id, parent_id, ts_utc, kind, name, client, transport, key_id, key_label, duration_ms, status, error,
                  args_json, result_chars, result_preview, note_ids, model, input_tokens, output_tokens)
                VALUES ($id, $parent, $ts, $kind, $name, $client, $transport, $keyId, $keyLabel, $duration, $status, $error,
                  $args, $chars, $preview, $notes, $model, $in, $out)
                """,
                ("$id", e.Id), ("$parent", e.ParentId), ("$ts", Iso(e.TimestampUtc)), ("$kind", e.Kind), ("$name", e.Name),
                ("$client", e.Client), ("$transport", e.Transport), ("$keyId", e.KeyId), ("$keyLabel", e.KeyLabel),
                ("$duration", e.DurationMs), ("$status", e.Status), ("$error", e.Error), ("$args", e.ArgsJson),
                ("$chars", e.ResultChars), ("$preview", e.ResultPreview),
                ("$notes", e.NoteIds.Count == 0 ? null : JsonSerializer.Serialize(e.NoteIds)),
                ("$model", e.Model), ("$in", e.InputTokens), ("$out", e.OutputTokens));
            if (Interlocked.Increment(ref _writes) % PruneEvery == 1) Prune(c);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
        {
            // best effort
        }
    }

    public ActivityPage Query(ActivityQuery q)
    {
        var limit = Math.Clamp(q.Limit, 1, MaxLimit);
        var where = new List<string>();
        var args = new List<(string, object?)>();
        if (q.Kind is { Length: > 0 } kind) { where.Add("kind = $kind"); args.Add(("$kind", kind)); }
        else where.Add("parent_id IS NULL");
        if (q.Client is { Length: > 0 } client) { where.Add("(client = $client OR key_label = $client)"); args.Add(("$client", client)); }
        if (q.Text is { Length: > 0 } text)
        {
            where.Add("(name LIKE $q OR args_json LIKE $q OR client LIKE $q OR key_label LIKE $q OR error LIKE $q OR result_preview LIKE $q)");
            args.Add(("$q", $"%{text}%"));
        }
        if (q.Before is { } before) { where.Add("rowid < $before"); args.Add(("$before", before)); }
        args.Add(("$limit", limit + 1));

        using var c = Open();
        var items = Read(c, $"SELECT {Columns}, (SELECT count(*) FROM {Table} ch WHERE ch.parent_id = t.id) FROM {Table} t WHERE {string.Join(" AND ", where)} ORDER BY rowid DESC LIMIT $limit", args);
        var more = items.Count > limit;
        if (more) items.RemoveAt(items.Count - 1);
        return new ActivityPage(items, more ? items[^1].Seq : null);
    }

    /// <summary>Entries caused by <paramref name="parentId"/> (e.g. the AI calls behind an agent's search), oldest first.</summary>
    public IReadOnlyList<ActivityEntry> Children(string parentId)
    {
        using var c = Open();
        return Read(c, $"SELECT {Columns}, 0 FROM {Table} t WHERE parent_id = $parent ORDER BY rowid LIMIT {MaxLimit}", [("$parent", parentId)]);
    }

    public ActivitySummary Summary(DateTime sinceUtc)
    {
        using var c = Open();
        var rows = Read(c, $"SELECT {Columns}, 0 FROM {Table} t WHERE ts_utc >= $since", [("$since", Iso(sinceUtc))]);
        var agent = rows.Where(r => r.Kind != ActivityKinds.Ai).ToList();
        var ai = rows.Where(r => r.Kind == ActivityKinds.Ai).ToList();

        static List<ActivityCount> Count(IEnumerable<(string Name, DateTime Ts)> items) => items
            .GroupBy(x => x.Name)
            .Select(g => new ActivityCount(g.Key, g.Count(), g.Max(x => x.Ts)))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Name)
            .ToList();

        return new ActivitySummary(
            sinceUtc,
            agent.Count,
            ai.Count,
            rows.Count(r => r.Status != "ok"),
            ai.Sum(r => r.InputTokens ?? 0),
            ai.Sum(r => r.OutputTokens ?? 0),
            agent.SelectMany(r => r.NoteIds).Distinct().Count(),
            Count(agent.Select(r => (ClientLabel(r), r.TimestampUtc))),
            Count(agent.Select(r => (r.Name, r.TimestampUtc))));
    }

    /// <summary>How an agent is shown: the API key's label if there is one, otherwise the client it reported.</summary>
    public static string ClientLabel(ActivityEntry e) => e.KeyLabel ?? e.Client ?? (e.Transport == "stdio" ? "stdio" : "unknown");

    public int Clear()
    {
        using var c = Open();
        return Execute(c, $"DELETE FROM {Table}");
    }

    private void Prune(SqliteConnection c)
    {
        Execute(c, $"DELETE FROM {Table} WHERE ts_utc < $cutoff", ("$cutoff", Iso(DateTime.UtcNow.AddDays(-Math.Max(1, _options.RetentionDays)))));
        Execute(c, $"DELETE FROM {Table} WHERE rowid <= (SELECT rowid FROM {Table} ORDER BY rowid DESC LIMIT 1 OFFSET $max)", ("$max", Math.Max(1, _options.MaxEntries)));
    }

    private static List<ActivityEntry> Read(SqliteConnection c, string sql, IEnumerable<(string Name, object? Value)> args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        var list = new List<ActivityEntry>();
        while (r.Read())
        {
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            long? L(int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
            list.Add(new ActivityEntry
            {
                Seq = r.GetInt64(0),
                Id = r.GetString(1),
                ParentId = S(2),
                TimestampUtc = DateTime.Parse(r.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime(),
                Kind = r.GetString(4),
                Name = r.GetString(5),
                Client = S(6),
                Transport = S(7),
                KeyId = S(8),
                KeyLabel = S(9),
                DurationMs = r.GetInt64(10),
                Status = r.GetString(11),
                Error = S(12),
                ArgsJson = S(13),
                ResultChars = L(14),
                ResultPreview = S(15),
                NoteIds = S(16) is { } notes ? JsonSerializer.Deserialize<List<Guid>>(notes) ?? [] : [],
                Model = S(17),
                InputTokens = L(18),
                OutputTokens = L(19),
                ChildCount = r.GetInt32(20),
            });
        }
        return list;
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    private static int Execute(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    private static string Iso(DateTime utc) => utc.ToUniversalTime().ToString("O");
}
