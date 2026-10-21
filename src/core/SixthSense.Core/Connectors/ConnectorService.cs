using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SixthSense.Core.Ingest;
using SixthSense.Core.Model;
using SixthSense.Core.Storage;

namespace SixthSense.Core.Connectors;

/// <param name="Configured">The server has an app registration for it, so users can connect.</param>
/// <param name="Connection">The current user's connection, if any.</param>
/// <param name="Api">The service's own API agents can call directly (<see cref="IApiConnector"/>), if any.</param>
/// <param name="ApiPermissions">What those calls can reach.</param>
public sealed record ConnectorStatus(string Id, string Name, string Description, bool Configured, IReadOnlyList<ConnectorSource> Sources, Connection? Connection,
    string? Api = null, string? ApiPermissions = null);

public sealed record SaveResult(string Ref, Guid? NoteId, string? Title, string? Error, bool Updated = false);

/// <summary>
/// The user's connected services: connecting (OAuth), searching and reading their content for agents and the UI, and
/// saving items into the knowledge with their origin, so they can be found, cited and refreshed later.
/// </summary>
public sealed class ConnectorService(
    IEnumerable<IConnector> connectors,
    ConnectionStore connections,
    FileImportService importer,
    IngestQueue queue,
    ILogger<ConnectorService> log)
{
    /// <summary>Largest file read or saved from a service (the same limit as uploads).</summary>
    public const long MaxFileSize = FileImportService.MaxFileSize;

    private readonly IReadOnlyList<IConnector> _connectors = connectors.ToList();
    private readonly ConcurrentDictionary<(string, string), SemaphoreSlim> _refreshLocks = new();

    public IReadOnlyList<IConnector> Connectors => _connectors;

    public IConnector? Find(string id) => _connectors.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<ConnectorStatus> List(string userKey)
    {
        var mine = connections.List(userKey).ToDictionary(c => c.Connector);
        return _connectors.Select(c => new ConnectorStatus(c.Id, c.Name, c.Description, c.IsConfigured, c.Sources, mine.GetValueOrDefault(c.Id),
            (c as IApiConnector)?.ApiName, (c as IApiConnector)?.ApiPermissions)).ToList();
    }

    public Connection? GetConnection(string userKey, string connectorId) => connections.Get(userKey, connectorId)?.Connection;

    // ------------------------------------------------------------------ connecting

    /// <summary>The URL to send the user to; <paramref name="state"/> comes back to the callback unchanged.</summary>
    public string AuthorizeUrl(string connectorId, string redirectUri, string state, string codeChallenge)
    {
        var c = Require(connectorId);
        if (!c.IsConfigured) throw new ConnectorException(ConnectorErrorKind.NotConnected, $"{c.Name} isn't set up on this server (see docs/configuration.md#connectors).");
        return c.AuthorizeUrl(redirectUri, state, codeChallenge);
    }

    public async Task<Connection> CompleteConnectAsync(string userKey, string connectorId, string code, string redirectUri, string codeVerifier, CancellationToken ct)
    {
        var c = Require(connectorId);
        var tokens = await c.RedeemCodeAsync(code, redirectUri, codeVerifier, ct);
        var account = await c.GetAccountAsync(tokens.AccessToken, ct);
        log.LogInformation("Connected {Connector} for {User}", c.Id, userKey);
        return connections.Save(userKey, c.Id, account, tokens);
    }

    /// <summary>Forgets the connection and its tokens. Notes saved from it stay.</summary>
    public bool Disconnect(string userKey, string connectorId) => connections.Delete(userKey, Require(connectorId).Id);

    // ------------------------------------------------------------------ reading

    public async Task<ExternalPage> SearchAsync(KnowledgeStore store, string userKey, string connectorId, ExternalQuery query, CancellationToken ct)
    {
        var c = Require(connectorId);
        var sources = query.Sources?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim().ToLowerInvariant()).Distinct().ToList() ?? [];
        if (sources.FirstOrDefault(s => c.Sources.All(x => x.Id != s)) is { } unknown)
            throw new ConnectorException(ConnectorErrorKind.BadRequest, $"{c.Name} has no source '{unknown}'. Sources: {string.Join(", ", c.Sources.Select(s => s.Id))}.");
        if (query.Since is { } since && query.Until is { } until && until < since)
            throw new ConnectorException(ConnectorErrorKind.BadRequest, "'until' is before 'since'.");

        var page = await c.SearchAsync(Session(userKey, c), query with { Sources = sources, Top = Math.Clamp(query.Top, 1, 50) }, ct);
        var snapshot = await store.GetSnapshotAsync(ct);
        var saved = snapshot.Notes.Values.Where(n => n.Data.Origin is not null).GroupBy(n => n.Data.Origin!.Ref).ToDictionary(g => g.Key, g => g.MaxBy(n => n.Data.UpdatedUtc)!.Id);
        return page with { Items = page.Items.Select(i => saved.TryGetValue(i.Ref, out var id) ? i with { NoteId = id } : i).ToList() };
    }

    /// <summary>One item as markdown; files are converted (PDF, Office, …) when possible.</summary>
    public async Task<ExternalDocument> ReadAsync(KnowledgeStore store, string userKey, string itemRef, CancellationToken ct)
    {
        var (c, source, id) = Resolve(itemRef);
        var doc = await c.FetchAsync(Session(userKey, c), source, id, ct);
        if (doc.File is { } bytes && doc.Item.FileName is { } name) doc = doc with { Markdown = await FileMarkdownAsync(doc.Markdown, name, bytes, ct) };
        var note = (await store.GetSnapshotAsync(ct)).FindNoteByOrigin(doc.Item.Ref);
        return doc with { Item = doc.Item with { NoteId = note?.Id } };
    }

    /// <summary>
    /// Saves an item as a note (files keep their original), remembering where it came from. Saving it again updates
    /// that note instead of adding another. <paramref name="folderPath"/> pins it; otherwise it is organized by topic.
    /// </summary>
    public async Task<SaveResult> SaveAsync(KnowledgeStore store, string userKey, string itemRef, string? folderPath, CancellationToken ct)
    {
        try
        {
            var (c, source, id) = Resolve(itemRef);
            var doc = await c.FetchAsync(Session(userKey, c), source, id, ct);
            var item = doc.Item;
            var existing = (await store.GetSnapshotAsync(ct)).FindNoteByOrigin(item.Ref);
            var folder = string.IsNullOrWhiteSpace(folderPath) ? null : folderPath;

            Guid noteId;
            string title;
            if (doc.File is { } bytes && item.FileName is { } fileName)
            {
                var r = await importer.ImportAsync(store, userKey, fileName, new MemoryStream(bytes, writable: false), new ImportOptions(folder, ReplaceNoteId: existing?.Id), ct);
                if (r.Error is not null) return new SaveResult(item.Ref, null, null, r.Error);
                (noteId, title) = (r.NoteId!.Value, r.Title!);
            }
            else if (existing is not null)
            {
                var note = await store.UpdateNoteAsync(existing.Id, new NotePatch(Title: item.Title, Markdown: doc.Markdown, FolderPath: folder), ct);
                (noteId, title) = (existing.Id, note!.Title);
                queue.EnqueueNote(userKey, noteId);
            }
            else
            {
                var note = await store.CreateNoteAsync(new NoteInput(item.Title, doc.Markdown, folder, Source: "connector:" + c.Id), ct);
                (noteId, title) = (note.Id, note.Title);
                queue.EnqueueNote(userKey, noteId);
            }

            var account = connections.Get(userKey, c.Id)?.Connection.Account;
            await store.UpdateNoteDataAsync(noteId, d => d.Origin = new NoteOrigin
            {
                Connector = c.Id,
                Source = source,
                SourceName = c.Sources.FirstOrDefault(s => s.Id == source)?.Name ?? source,
                Ref = item.Ref,
                Account = account,
                Url = item.Url,
                Author = item.Author,
                DateUtc = item.DateUtc,
                SavedUtc = DateTime.UtcNow,
            }, ct);
            return new SaveResult(item.Ref, noteId, title, null, Updated: existing is not null);
        }
        catch (ConnectorException e)
        {
            return new SaveResult(itemRef, null, null, e.Message);
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            // E.g. the connection dropped while a file was downloading.
            log.LogWarning(e, "Saving {Ref} failed", itemRef);
            return new SaveResult(itemRef, null, null, $"Download failed: {e.Message}");
        }
    }

    /// <summary>A read-only call to the service's own API as the user (see <see cref="IApiConnector"/>).</summary>
    public Task<ApiResponse> ApiGetAsync(string userKey, string connectorId, string path, int maxChars, CancellationToken ct)
    {
        var c = Require(connectorId);
        if (c is not IApiConnector api) throw new ConnectorException(ConnectorErrorKind.BadRequest, $"{c.Name} can't be called directly.");
        if (string.IsNullOrWhiteSpace(path)) throw new ConnectorException(ConnectorErrorKind.BadRequest, "Give a path, e.g. 'me/messages?$top=5'.");
        return api.ApiGetAsync(Session(userKey, c), path, Math.Clamp(maxChars, 1000, 200_000), ct);
    }

    /// <summary>Fetches a saved note's item again and replaces the note's text with the current version.</summary>
    public async Task<SaveResult?> RefreshNoteAsync(KnowledgeStore store, string userKey, Guid noteId, CancellationToken ct)
    {
        var snapshot = await store.GetSnapshotAsync(ct);
        if (!snapshot.Notes.TryGetValue(noteId, out var note) || note.Data.Origin is not { } origin) return null;
        return await SaveAsync(store, userKey, origin.Ref, null, ct);
    }

    // ------------------------------------------------------------------ helpers

    private IConnector Require(string connectorId) =>
        Find(connectorId) ?? throw new ConnectorException(ConnectorErrorKind.NotFound, $"Unknown connector '{connectorId}'. Available: {string.Join(", ", _connectors.Select(c => c.Id))}.");

    private (IConnector Connector, string Source, string Id) Resolve(string itemRef)
    {
        if (!ItemRef.TryParse(itemRef, out var connector, out var source, out var id))
            throw new ConnectorException(ConnectorErrorKind.BadRequest, $"'{itemRef}' is not an item reference (expected <connector>:<source>:<id>, as returned by search).");
        var c = Require(connector);
        if (c.Sources.All(s => s.Id != source)) throw new ConnectorException(ConnectorErrorKind.BadRequest, $"{c.Name} has no source '{source}'.");
        return (c, source, id);
    }

    private static async Task<string> FileMarkdownAsync(string header, string fileName, byte[] bytes, CancellationToken ct)
    {
        if (!DocumentImporter.IsSupported(fileName))
            return header + "\n_This file type can't be converted to text; save it to keep the original._\n";
        try
        {
            var doc = await DocumentImporter.ImportAsync(fileName, new MemoryStream(bytes, writable: false), ct);
            return header + "\n---\n\n" + doc.Markdown;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return header + $"\n_No text could be extracted ({e.Message}); save it to keep the original._\n";
        }
    }

    private UserSession Session(string userKey, IConnector c) => new(this, userKey, c);

    private sealed class UserSession(ConnectorService service, string userKey, IConnector connector) : IConnectorSession
    {
        private string? _rejected;

        public async Task<string> AccessTokenAsync(bool forceRefresh, CancellationToken ct)
        {
            var token = await service.AccessTokenAsync(userKey, connector, forceRefresh ? _rejected : null, ct);
            _rejected = token;
            return token;
        }
    }

    /// <summary>A valid access token, refreshed when it expires soon or when <paramref name="rejected"/> was turned down.</summary>
    private async Task<string> AccessTokenAsync(string userKey, IConnector c, string? rejected, CancellationToken ct)
    {
        bool Usable(OAuthTokens t) => t.AccessToken.Length > 0 && t.AccessToken != rejected && t.ExpiresUtc > DateTime.UtcNow.AddMinutes(2);

        var entry = connections.Get(userKey, c.Id)
                    ?? throw new ConnectorException(ConnectorErrorKind.NotConnected, $"{c.Name} isn't connected. Connect it in SixthSense under Connectors.");
        if (entry.Connection.LastError is { } error) throw new ConnectorException(ConnectorErrorKind.Reconnect, $"{c.Name} needs to be connected again: {error}");
        if (Usable(entry.Tokens)) return entry.Tokens.AccessToken;

        var gate = _refreshLocks.GetOrAdd((userKey, c.Id), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // Another request may have refreshed it while this one waited.
            var current = connections.Get(userKey, c.Id)?.Tokens ?? entry.Tokens;
            if (Usable(current)) return current.AccessToken;
            if (current.RefreshToken is not { Length: > 0 } refresh)
            {
                connections.SetError(userKey, c.Id, "The sign-in expired.");
                throw new ConnectorException(ConnectorErrorKind.Reconnect, $"{c.Name} needs to be connected again: the sign-in expired.");
            }
            OAuthTokens fresh;
            try { fresh = await c.RefreshAsync(refresh, ct); }
            catch (ConnectorException e) when (e.Kind == ConnectorErrorKind.Reconnect)
            {
                connections.SetError(userKey, c.Id, e.Message);
                throw new ConnectorException(ConnectorErrorKind.Reconnect, $"{c.Name} needs to be connected again: {e.Message}");
            }
            // Some services rotate refresh tokens, others keep the old one.
            fresh = fresh with { RefreshToken = fresh.RefreshToken ?? refresh };
            connections.UpdateTokens(userKey, c.Id, fresh);
            return fresh.AccessToken;
        }
        finally
        {
            gate.Release();
        }
    }
}
