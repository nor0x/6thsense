using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SixthSense.Core.Ingest;

namespace SixthSense.Core.Connectors;

/// <summary>The HTTP client connectors talk to their services with (replaced in tests).</summary>
public sealed class ConnectorHttp(HttpMessageHandler? handler = null)
{
    public HttpClient Client { get; } = new(handler ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15) })
    {
        Timeout = TimeSpan.FromSeconds(100),
    };
}

/// <summary>
/// Microsoft 365 through Microsoft Graph: Outlook mail and calendar, OneDrive files, OneNote pages and To Do tasks, for
/// work, school and personal Microsoft accounts. Signs in with OAuth 2 against Microsoft Entra ID (authorization code + PKCE).
/// </summary>
public sealed partial class MicrosoftGraphConnector(IOptions<ConnectorOptions> options, ConnectorHttp http, ILogger<MicrosoftGraphConnector> log) : IApiConnector
{
    public const string ConnectorId = "microsoft";

    private readonly MicrosoftConnectorOptions _o = options.Value.Microsoft;
    private string Graph => _o.GraphUrl.TrimEnd('/');
    private string TokenEndpoint => $"{_o.Authority.TrimEnd('/')}/{_o.Tenant}/oauth2/v2.0/token";

    public string Id => ConnectorId;
    public string Name => "Microsoft 365";
    public string Description => "Outlook mail and calendar, OneDrive files, OneNote and To Do. Work, school and personal Microsoft accounts.";
    public bool IsConfigured => !string.IsNullOrWhiteSpace(_o.ClientId);
    public string? ConfiguredRedirectUri => string.IsNullOrWhiteSpace(_o.RedirectUri) ? null : _o.RedirectUri;

    public IReadOnlyList<ConnectorSource> Sources { get; } =
    [
        new("mail", "Outlook mail", "Email in all folders. Keywords search subject, body and people (work and school accounts also take Outlook syntax like from:, subject:, hasattachments:yes); since/until filter by date received. Without keywords: newest first."),
        new("calendar", "Outlook calendar", "Events, including each occurrence of recurring ones. Without keywords: upcoming events (the next 14 days, or since/until). Keywords match subject, location, people and description within since/until (default: 90 days back and ahead)."),
        new("files", "OneDrive", "Files in OneDrive. Keywords search names and contents; without keywords: recently used files (or the newest at the top of OneDrive). Documents (PDF, Word, Excel, PowerPoint, …) are converted to text when read or saved."),
        new("onenote", "OneNote", "Pages in all notebooks. Keywords match page titles; without keywords: recently changed pages."),
        new("todo", "Microsoft To Do", "Tasks in all lists. Keywords match title and notes; without keywords: open tasks, due soonest first."),
    ];

    // ------------------------------------------------------------------ sign-in

    public string AuthorizeUrl(string redirectUri, string state, string codeChallenge) =>
        $"{_o.Authority.TrimEnd('/')}/{_o.Tenant}/oauth2/v2.0/authorize?" + Query(
            ("client_id", _o.ClientId!),
            ("response_type", "code"),
            ("redirect_uri", redirectUri),
            ("response_mode", "query"),
            ("scope", _o.Scopes),
            ("state", state),
            ("code_challenge", codeChallenge),
            ("code_challenge_method", "S256"),
            ("prompt", "select_account"));

    public Task<OAuthTokens> RedeemCodeAsync(string code, string redirectUri, string codeVerifier, CancellationToken ct) =>
        TokenAsync([("grant_type", "authorization_code"), ("code", code), ("redirect_uri", redirectUri), ("code_verifier", codeVerifier)], ct);

    public Task<OAuthTokens> RefreshAsync(string refreshToken, CancellationToken ct) =>
        TokenAsync([("grant_type", "refresh_token"), ("refresh_token", refreshToken)], ct);

    private async Task<OAuthTokens> TokenAsync(List<(string, string)> form, CancellationToken ct)
    {
        form.Add(("client_id", _o.ClientId ?? ""));
        form.Add(("scope", _o.Scopes));
        if (!string.IsNullOrWhiteSpace(_o.ClientSecret)) form.Add(("client_secret", _o.ClientSecret));
        HttpResponseMessage response;
        try
        {
            response = await http.Client.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2))), ct);
        }
        catch (HttpRequestException e)
        {
            throw new ConnectorException(ConnectorErrorKind.Upstream, $"Microsoft sign-in is unreachable: {e.Message}", e);
        }
        using (response)
        {
            var body = await ReadJsonAsync(response, ct);
            if (!response.IsSuccessStatusCode)
            {
                var error = body?["error"]?.GetValue<string>();
                // AADSTS messages carry a trace id and timestamp on later lines.
                var description = body?["error_description"]?.GetValue<string>()?.Split('\n')[0].Trim() ?? response.ReasonPhrase;
                log.LogWarning("Microsoft token request failed: {Error} {Description}", error, description);
                throw new ConnectorException(error is "invalid_grant" or "interaction_required" ? ConnectorErrorKind.Reconnect : ConnectorErrorKind.Upstream,
                    $"Microsoft sign-in failed: {description}");
            }
            var access = body?["access_token"]?.GetValue<string>() ?? throw new ConnectorException(ConnectorErrorKind.Upstream, "Microsoft sign-in returned no access token.");
            var expires = body?["expires_in"] is { } e ? Number(e) : 3600;
            return new OAuthTokens(access, body?["refresh_token"]?.GetValue<string>(), DateTime.UtcNow.AddSeconds(expires));
        }
    }

    public async Task<ConnectedAccount> GetAccountAsync(string accessToken, CancellationToken ct)
    {
        var me = await GetJsonAsync(new FixedSession(accessToken), $"{Graph}/me?$select=displayName,mail,userPrincipalName", ct);
        var account = Str(me, "mail") ?? Str(me, "userPrincipalName") ?? "Microsoft account";
        return new ConnectedAccount(account, Str(me, "displayName"));
    }

    private sealed class FixedSession(string token) : IConnectorSession
    {
        public Task<string> AccessTokenAsync(bool forceRefresh, CancellationToken ct) => Task.FromResult(token);
    }

    // ------------------------------------------------------------------ search

    public async Task<ExternalPage> SearchAsync(IConnectorSession session, ExternalQuery query, CancellationToken ct)
    {
        var text = query.Text?.Trim() is { Length: > 0 } t ? t : null;
        var q = query with { Text = text };
        if (query.Cursor is { Length: > 0 } cursor)
        {
            var (source, url) = DecodeCursor(cursor);
            return await SearchSourceAsync(session, source, q, url, ct);
        }

        var sources = query.Sources is { Count: > 0 } s ? s : Sources.Select(x => x.Id).ToList();
        if (sources.Count == 1) return await SearchSourceAsync(session, sources[0], q, null, ct);

        // All sources at once: each gets its own top results; a failing source (e.g. a missing permission) is reported, not fatal.
        var tasks = sources.Select(async source =>
        {
            try { return (source, page: await SearchSourceAsync(session, source, q, null, ct), error: (ConnectorException?)null); }
            catch (ConnectorException e) when (e.Kind is ConnectorErrorKind.Forbidden or ConnectorErrorKind.Upstream or ConnectorErrorKind.BadRequest or ConnectorErrorKind.NotFound)
            {
                return (source, page: new ExternalPage([]), error: e);
            }
        }).ToList();
        var results = await Task.WhenAll(tasks);
        if (results.All(r => r.error is not null)) throw results[0].error!;
        return new ExternalPage(
            results.SelectMany(r => r.page.Items).ToList(),
            null,
            results.Where(r => r.error is not null).Select(r => $"{SourceName(r.source)}: {r.error!.Message}").ToList());
    }

    private Task<ExternalPage> SearchSourceAsync(IConnectorSession session, string source, ExternalQuery q, string? next, CancellationToken ct) => source switch
    {
        "mail" => SearchMailAsync(session, q, next, ct),
        "calendar" => SearchCalendarAsync(session, q, next, ct),
        "files" => SearchFilesAsync(session, q, next, ct),
        "onenote" => SearchOneNoteAsync(session, q, next, ct),
        "todo" => SearchTasksAsync(session, q, ct),
        _ => throw new ConnectorException(ConnectorErrorKind.BadRequest, $"Unknown source '{source}'."),
    };

    private const string MailFields = "id,subject,from,receivedDateTime,bodyPreview,webLink,hasAttachments";

    private async Task<ExternalPage> SearchMailAsync(IConnectorSession session, ExternalQuery q, string? next, CancellationToken ct)
    {
        string url;
        var dated = q.Since is not null || q.Until is not null;
        if (next is not null) url = next;
        else if (q.Text is { } text)
        {
            // $search can't be combined with $filter on messages, and Outlook.com (personal) mailboxes don't reliably
            // honour property restrictions like received>= in it: search the words, then keep the dates asked for here.
            url = $"{Graph}/me/messages?$search={Uri.EscapeDataString($"\"{text.Replace("\"", " ").Trim()}\"")}&$top={(dated ? 50 : q.Top)}&$select={MailFields}";
        }
        else
        {
            var filters = new List<string>();
            if (q.Since is { } since) filters.Add($"receivedDateTime ge {IsoZ(since)}");
            if (q.Until is { } until) filters.Add($"receivedDateTime le {IsoZ(until)}");
            url = $"{Graph}/me/messages?$orderby=receivedDateTime desc&$top={q.Top}&$select={MailFields}" +
                  (filters.Count > 0 ? "&$filter=" + Uri.EscapeDataString(string.Join(" and ", filters)) : "");
        }
        var json = await GetJsonAsync(session, url, ct);
        var items = Values(json).Select(MailItem).Where(i => InRange(i.DateUtc, q)).Take(q.Text is not null && dated ? q.Top : int.MaxValue).ToList();
        return new ExternalPage(items, Cursor("mail", json));
    }

    private ExternalItem MailItem(JsonNode m)
    {
        var id = Str(m, "id")!;
        return new ExternalItem(
            ItemRef.Create(Id, "mail", id), Id, "mail",
            Str(m, "subject") is { Length: > 0 } s ? s : "(no subject)",
            Clip(Str(m, "bodyPreview"), 240),
            Person(m["from"]?["emailAddress"]),
            Date(m, "receivedDateTime"),
            Str(m, "webLink"),
            m["hasAttachments"]?.GetValue<bool>() == true ? "has attachments" : null);
    }

    private const string EventFields = "id,subject,start,end,isAllDay,location,organizer,attendees,bodyPreview,webLink,isCancelled,onlineMeeting";

    private async Task<ExternalPage> SearchCalendarAsync(IConnectorSession session, ExternalQuery q, string? next, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (q.Text is null)
        {
            var from = q.Since ?? now.Date;
            var to = q.Until ?? from.AddDays(14);
            var url = next ?? $"{Graph}/me/calendarView?startDateTime={IsoZ(from)}&endDateTime={IsoZ(to)}&$orderby=start/dateTime&$top={q.Top}&$select={EventFields}";
            var json = await GetJsonAsync(session, url, ct, Utc);
            return new ExternalPage(Values(json).Select(EventItem).ToList(), Cursor("calendar", json));
        }

        // Graph can't search events by keyword: read the window and match here.
        var start = q.Since ?? now.Date.AddDays(-90);
        var end = q.Until ?? now.Date.AddDays(90);
        var terms = Terms(q.Text);
        var matches = new List<ExternalItem>();
        string? page = $"{Graph}/me/calendarView?startDateTime={IsoZ(start)}&endDateTime={IsoZ(end)}&$orderby=start/dateTime&$top=200&$select={EventFields}";
        for (var i = 0; page is not null && i < 5 && matches.Count < q.Top; i++)
        {
            var json = await GetJsonAsync(session, page, ct, Utc);
            foreach (var e in Values(json))
            {
                var haystack = string.Join(' ', Str(e, "subject"), Str(e, "bodyPreview"), e["location"]?["displayName"]?.GetValue<string>(),
                    Person(e["organizer"]?["emailAddress"]), string.Join(' ', (e["attendees"]?.AsArray() ?? []).Select(a => Person(a?["emailAddress"]))));
                if (terms.All(t => haystack.Contains(t, StringComparison.OrdinalIgnoreCase))) matches.Add(EventItem(e));
            }
            page = Str(json, "@odata.nextLink");
        }
        return new ExternalPage(matches.Take(q.Top).ToList());
    }

    private ExternalItem EventItem(JsonNode e)
    {
        var start = GraphDateTime(e["start"]);
        var end = GraphDateTime(e["end"]);
        var allDay = e["isAllDay"]?.GetValue<bool>() == true;
        var details = new List<string>();
        if (start is { } s)
            details.Add(allDay ? "all day" : end is { } en ? $"{s:HH:mm}–{en:HH:mm} UTC" : $"{s:HH:mm} UTC");
        if (e["location"]?["displayName"]?.GetValue<string>() is { Length: > 0 } where) details.Add(where);
        if (e["attendees"]?.AsArray() is { Count: > 0 } people) details.Add($"{people.Count} attendee{(people.Count == 1 ? "" : "s")}");
        if (e["isCancelled"]?.GetValue<bool>() == true) details.Add("cancelled");
        return new ExternalItem(
            ItemRef.Create(Id, "calendar", Str(e, "id")!), Id, "calendar",
            Str(e, "subject") is { Length: > 0 } subject ? subject : "(no title)",
            Clip(Str(e, "bodyPreview"), 240),
            Person(e["organizer"]?["emailAddress"]),
            start,
            Str(e, "webLink"),
            string.Join(" · ", details));
    }

    private const string FileFields = "id,name,size,webUrl,lastModifiedDateTime,file,folder,package,parentReference,lastModifiedBy,remoteItem";

    private async Task<ExternalPage> SearchFilesAsync(IConnectorSession session, ExternalQuery q, string? next, CancellationToken ct)
    {
        JsonNode json;
        if (next is not null) json = await GetJsonAsync(session, next, ct);
        else if (q.Text is { } text)
            json = await GetJsonAsync(session, $"{Graph}/me/drive/root/search(q='{Uri.EscapeDataString(text.Replace("'", "''"))}')?$top={q.Top}&$select={FileFields}", ct);
        else
        {
            // Microsoft is retiring the "recent" list (degraded until November 2026, then empty); without it, list the files at
            // the top of the drive, newest first. Sorted here: OneDrive personal and business differ in what $orderby they allow.
            JsonNode? recent = null;
            try { recent = await GetJsonAsync(session, $"{Graph}/me/drive/recent?$top={q.Top}", ct); }
            catch (ConnectorException e) when (e.Kind is not (ConnectorErrorKind.Reconnect or ConnectorErrorKind.NotConnected)) { }
            if (recent is not null && Values(recent).Any(f => f["folder"] is null)) json = recent;
            else
            {
                var children = await GetJsonAsync(session, $"{Graph}/me/drive/root/children?$top=200&$select={FileFields}", ct);
                var newest = Values(children).OrderByDescending(f => Date(f, "lastModifiedDateTime")).Select(f => f.DeepClone()).ToArray();
                json = new JsonObject { ["value"] = new JsonArray(newest) };
            }
        }
        var items = Values(json)
            .Select(f => f["remoteItem"] is { } remote ? Merge(remote, f) : f)
            .Where(f => f["folder"] is null && f["package"] is null)
            .Select(FileItem)
            .Where(f => InRange(f.DateUtc, q))
            .Take(q.Top)
            .ToList();
        return new ExternalPage(items, Cursor("files", json));
    }

    /// <summary>Items shared from another drive come as <c>remoteItem</c>; it has the real ids, the outer item the name.</summary>
    private static JsonNode Merge(JsonNode remote, JsonNode outer)
    {
        var merged = remote.DeepClone();
        if (merged["name"] is null && Str(outer, "name") is { } name) merged["name"] = name;
        return merged;
    }

    private ExternalItem FileItem(JsonNode f)
    {
        var drive = f["parentReference"]?["driveId"]?.GetValue<string>() ?? "me";
        var name = Str(f, "name") ?? "file";
        var size = f["size"] is { } sz ? (long?)Number(sz) : null;
        var folder = FolderOf(f);
        var details = string.Join(" · ", new[] { folder, size is { } b ? FormatSize(b) : null }.Where(x => !string.IsNullOrEmpty(x)));
        return new ExternalItem(
            ItemRef.Create(Id, "files", $"{drive}|{Str(f, "id")}"), Id, "files",
            name, null,
            f["lastModifiedBy"]?["user"]?["displayName"]?.GetValue<string>(),
            Date(f, "lastModifiedDateTime"),
            Str(f, "webUrl"),
            details.Length > 0 ? details : null,
            name, size);
    }

    private static string? FolderOf(JsonNode f)
    {
        var path = f["parentReference"]?["path"]?.GetValue<string>();
        if (path is null) return null;
        var colon = path.IndexOf(':');
        var folder = Uri.UnescapeDataString(colon >= 0 ? path[(colon + 1)..] : path).Trim('/');
        return folder.Length == 0 ? "OneDrive" : folder;
    }

    private const string PageFields = "id,title,createdDateTime,lastModifiedDateTime,links";
    private const string PageExpand = "parentSection($select=displayName),parentNotebook($select=displayName)";

    private async Task<ExternalPage> SearchOneNoteAsync(IConnectorSession session, ExternalQuery q, string? next, CancellationToken ct)
    {
        var filters = new List<string>();
        if (q.Text is { } text) filters.Add($"contains(tolower(title),'{text.ToLowerInvariant().Replace("'", "''")}')");
        if (q.Since is { } since) filters.Add($"lastModifiedDateTime ge {IsoZ(since)}");
        if (q.Until is { } until) filters.Add($"lastModifiedDateTime le {IsoZ(until)}");
        var newest = $"{Graph}/me/onenote/pages?$orderby=lastModifiedDateTime desc&$select={PageFields}&$expand={PageExpand}";
        var url = next ?? $"{newest}&$top={q.Top}" + (filters.Count > 0 ? "&$filter=" + Uri.EscapeDataString(string.Join(" and ", filters)) : "");
        try
        {
            var json = await GetJsonAsync(session, url, ct);
            return new ExternalPage(Values(json).Select(PageItem).ToList(), Cursor("onenote", json));
        }
        catch (ConnectorException e) when (e.Kind == ConnectorErrorKind.BadRequest && next is null && filters.Count > 0)
        {
            // Not every account supports these filters: read the newest pages and match them here.
            var json = await GetJsonAsync(session, $"{newest}&$top=100", ct);
            var terms = q.Text is { } t ? Terms(t) : [];
            return new ExternalPage(Values(json).Select(PageItem)
                .Where(p => terms.All(term => p.Title.Contains(term, StringComparison.OrdinalIgnoreCase)) && InRange(p.DateUtc, q))
                .Take(q.Top).ToList());
        }
    }

    private ExternalItem PageItem(JsonNode p) => new(
        ItemRef.Create(Id, "onenote", Str(p, "id")!), Id, "onenote",
        Str(p, "title") is { Length: > 0 } t ? t : "Untitled page",
        null, null,
        Date(p, "lastModifiedDateTime"),
        p["links"]?["oneNoteWebUrl"]?["href"]?.GetValue<string>(),
        string.Join(" › ", new[] { p["parentNotebook"]?["displayName"]?.GetValue<string>(), p["parentSection"]?["displayName"]?.GetValue<string>() }.Where(x => x is { Length: > 0 })));

    private async Task<ExternalPage> SearchTasksAsync(IConnectorSession session, ExternalQuery q, CancellationToken ct)
    {
        var lists = Values(await GetJsonAsync(session, $"{Graph}/me/todo/lists?$top=50", ct)).Take(25).ToList();
        var terms = q.Text is { } text ? Terms(text) : [];
        var perList = await Task.WhenAll(lists.Select(async l =>
        {
            var json = await GetJsonAsync(session, $"{Graph}/me/todo/lists/{Uri.EscapeDataString(Str(l, "id")!)}/tasks?$top=100", ct);
            return Values(json).Select(t => (List: Str(l, "displayName") ?? "Tasks", ListId: Str(l, "id")!, Task: t));
        }));
        var tasks = perList.SelectMany(x => x)
            // Without keywords only open tasks are listed; a search also finds completed ones.
            .Where(x => q.Text is not null || Str(x.Task, "status") != "completed")
            .Where(x => terms.All(term => $"{Str(x.Task, "title")} {x.Task["body"]?["content"]?.GetValue<string>()}".Contains(term, StringComparison.OrdinalIgnoreCase)))
            .Select(x => (Item: TaskItem(x.List, x.ListId, x.Task), Due: GraphDateTime(x.Task["dueDateTime"])))
            .Where(t => InRange(t.Item.DateUtc, q));
        var ordered = q.Text is null
            ? tasks.OrderBy(t => t.Due ?? DateTime.MaxValue).ThenByDescending(t => t.Item.DateUtc)
            : tasks.OrderByDescending(t => t.Item.DateUtc);
        return new ExternalPage(ordered.Select(t => t.Item).Take(q.Top).ToList());
    }

    private ExternalItem TaskItem(string list, string listId, JsonNode t)
    {
        var due = GraphDateTime(t["dueDateTime"]);
        var status = Str(t, "status") ?? "notStarted";
        var details = new List<string> { list };
        if (due is { } d) details.Add($"due {d:yyyy-MM-dd}");
        if (Str(t, "importance") == "high") details.Add("important");
        details.Add(Humanize(status));
        return new ExternalItem(
            ItemRef.Create(Id, "todo", $"{listId}|{Str(t, "id")}"), Id, "todo",
            Str(t, "title") is { Length: > 0 } title ? title : "(untitled task)",
            Clip(t["body"]?["content"]?.GetValue<string>(), 240),
            null,
            due ?? Date(t, "lastModifiedDateTime"),
            null,
            string.Join(" · ", details));
    }

    // ------------------------------------------------------------------ fetch

    public Task<ExternalDocument> FetchAsync(IConnectorSession session, string source, string id, CancellationToken ct) => source switch
    {
        "mail" => FetchMailAsync(session, id, ct),
        "calendar" => FetchEventAsync(session, id, ct),
        "files" => FetchFileAsync(session, id, ct),
        "onenote" => FetchPageAsync(session, id, ct),
        "todo" => FetchTaskAsync(session, id, ct),
        _ => throw new ConnectorException(ConnectorErrorKind.BadRequest, $"Unknown source '{source}'."),
    };

    private async Task<ExternalDocument> FetchMailAsync(IConnectorSession session, string id, CancellationToken ct)
    {
        var m = await GetJsonAsync(session, $"{Graph}/me/messages/{Uri.EscapeDataString(id)}?$select={MailFields},toRecipients,ccRecipients,body", ct, PlainText, Utc);
        var item = MailItem(m);
        var md = new StringBuilder($"# {item.Title}\n\n");
        md.Append($"**From:** {Person(m["from"]?["emailAddress"], withAddress: true)}  \n");
        if (People(m["toRecipients"]) is { Length: > 0 } to) md.Append($"**To:** {to}  \n");
        if (People(m["ccRecipients"]) is { Length: > 0 } cc) md.Append($"**Cc:** {cc}  \n");
        if (item.DateUtc is { } date) md.Append($"**Date:** {date:yyyy-MM-dd HH:mm} UTC  \n");
        if (item.Details is not null)
        {
            var attachments = await GetJsonAsync(session, $"{Graph}/me/messages/{Uri.EscapeDataString(id)}/attachments?$select=name,size", ct);
            if (Values(attachments).Select(a => $"{Str(a, "name")} ({FormatSize(a["size"] is { } s ? Number(s) : 0)})").ToList() is { Count: > 0 } names)
                md.Append($"**Attachments:** {string.Join(", ", names)}  \n");
        }
        md.Append("\n---\n\n").Append(Body(m));
        return new ExternalDocument(item, Tidy(md.ToString()));
    }

    private async Task<ExternalDocument> FetchEventAsync(IConnectorSession session, string id, CancellationToken ct)
    {
        var e = await GetJsonAsync(session, $"{Graph}/me/events/{Uri.EscapeDataString(id)}?$select={EventFields},body", ct, PlainText, Utc);
        var item = EventItem(e);
        var start = GraphDateTime(e["start"]);
        var end = GraphDateTime(e["end"]);
        var md = new StringBuilder($"# {item.Title}\n\n");
        if (start is { } s)
            md.Append(e["isAllDay"]?.GetValue<bool>() == true
                ? $"**When:** {s:ddd yyyy-MM-dd}, all day  \n"
                : $"**When:** {s:ddd yyyy-MM-dd HH:mm}{(end is { } en ? (en.Date == s.Date ? $"–{en:HH:mm}" : $" – {en:ddd yyyy-MM-dd HH:mm}") : "")} UTC  \n");
        if (e["location"]?["displayName"]?.GetValue<string>() is { Length: > 0 } where) md.Append($"**Where:** {where}  \n");
        md.Append($"**Organizer:** {Person(e["organizer"]?["emailAddress"], withAddress: true)}  \n");
        var attendees = (e["attendees"]?.AsArray() ?? []).OfType<JsonNode>()
            .Select(a => Person(a["emailAddress"]) + (a["status"]?["response"]?.GetValue<string>() is { } r and not "none" and not "notResponded" ? $" ({Humanize(r)})" : ""))
            .ToList();
        if (attendees.Count > 0) md.Append($"**Attendees:** {string.Join(", ", attendees)}  \n");
        if (e["onlineMeeting"]?["joinUrl"]?.GetValue<string>() is { Length: > 0 } join) md.Append($"**Online meeting:** <{join}>  \n");
        if (e["isCancelled"]?.GetValue<bool>() == true) md.Append("**Cancelled**  \n");
        if (Body(e) is { Length: > 0 } body) md.Append("\n---\n\n").Append(body);
        return new ExternalDocument(item, Tidy(md.ToString()));
    }

    private async Task<ExternalDocument> FetchFileAsync(IConnectorSession session, string id, CancellationToken ct)
    {
        var (drive, itemId) = Split(id);
        var baseUrl = drive == "me" ? $"{Graph}/me/drive/items/{Uri.EscapeDataString(itemId)}" : $"{Graph}/drives/{Uri.EscapeDataString(drive)}/items/{Uri.EscapeDataString(itemId)}";
        var f = await GetJsonAsync(session, $"{baseUrl}?$select={FileFields}", ct);
        if (f["folder"] is not null || f["package"] is not null) throw new ConnectorException(ConnectorErrorKind.BadRequest, $"'{Str(f, "name")}' is a folder, not a file.");
        var item = FileItem(f);
        if (item.Size > ConnectorService.MaxFileSize)
            throw new ConnectorException(ConnectorErrorKind.BadRequest, $"'{item.Title}' is larger than {ConnectorService.MaxFileSize / 1_000_000} MB.");
        // The download redirects to a pre-authenticated URL; HttpClient drops the Authorization header when following it.
        using var response = await SendAsync(session, $"{baseUrl}/content", ct, []);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        var md = new StringBuilder($"# {item.Title}\n\n");
        if (item.Details is not null) md.Append($"**In:** {item.Details}  \n");
        if (item.DateUtc is { } date) md.Append($"**Modified:** {date:yyyy-MM-dd HH:mm} UTC{(item.Author is { } by ? $" by {by}" : "")}  \n");
        return new ExternalDocument(item, md.ToString(), bytes);
    }

    private async Task<ExternalDocument> FetchPageAsync(IConnectorSession session, string id, CancellationToken ct)
    {
        var url = $"{Graph}/me/onenote/pages/{Uri.EscapeDataString(id)}";
        var p = await GetJsonAsync(session, $"{url}?$select={PageFields}&$expand={PageExpand}", ct);
        var item = PageItem(p);
        using var response = await SendAsync(session, $"{url}/content", ct, []);
        var html = await response.Content.ReadAsStringAsync(ct);
        string body;
        try { body = (await DocumentImporter.ImportAsync("page.html", new MemoryStream(Encoding.UTF8.GetBytes(html)), ct)).Markdown; }
        catch (Exception e) when (e is not OperationCanceledException) { body = StripTags(html); }
        // The page title is usually its first heading already.
        body = FirstLineRegex().Replace(body.TrimStart(), m => m.Groups[1].Value.Trim().Equals(item.Title, StringComparison.OrdinalIgnoreCase) ? "" : m.Value);
        var md = new StringBuilder($"# {item.Title}\n\n");
        if (item.Details is { Length: > 0 } where) md.Append($"**Notebook:** {where}  \n");
        if (item.DateUtc is { } date) md.Append($"**Modified:** {date:yyyy-MM-dd HH:mm} UTC  \n");
        md.Append("\n---\n\n").Append(body);
        return new ExternalDocument(item, Tidy(md.ToString()));
    }

    private async Task<ExternalDocument> FetchTaskAsync(IConnectorSession session, string id, CancellationToken ct)
    {
        var (listId, taskId) = Split(id);
        var list = await GetJsonAsync(session, $"{Graph}/me/todo/lists/{Uri.EscapeDataString(listId)}?$select=id,displayName", ct);
        var t = await GetJsonAsync(session, $"{Graph}/me/todo/lists/{Uri.EscapeDataString(listId)}/tasks/{Uri.EscapeDataString(taskId)}?$expand=checklistItems", ct);
        var item = TaskItem(Str(list, "displayName") ?? "Tasks", listId, t);
        var md = new StringBuilder($"# {item.Title}\n\n**List:** {Str(list, "displayName")}  \n**Status:** {Humanize(Str(t, "status") ?? "notStarted")}  \n");
        if (GraphDateTime(t["dueDateTime"]) is { } due) md.Append($"**Due:** {due:ddd yyyy-MM-dd}  \n");
        if (Str(t, "importance") is "high") md.Append("**Importance:** high  \n");
        if (GraphDateTime(t["reminderDateTime"]) is { } remind) md.Append($"**Reminder:** {remind:yyyy-MM-dd HH:mm} UTC  \n");
        if (t["checklistItems"]?.AsArray() is { Count: > 0 } steps)
        {
            md.Append("\n## Steps\n\n");
            foreach (var s in steps.OfType<JsonNode>())
                md.Append($"- [{(s["isChecked"]?.GetValue<bool>() == true ? "x" : " ")}] {Str(s, "displayName")}\n");
        }
        if (t["body"]?["content"]?.GetValue<string>() is { } notes && notes.Trim().Length > 0)
            md.Append("\n## Notes\n\n").Append(t["body"]?["contentType"]?.GetValue<string>() == "html" ? StripTags(notes) : notes);
        return new ExternalDocument(item, Tidy(md.ToString()));
    }

    // ------------------------------------------------------------------ direct Graph calls (agents)

    public string ApiName => "Microsoft Graph " + Graph[(Graph.LastIndexOf('/') + 1)..];
    public string ApiPermissions => _o.Scopes;

    private static readonly JsonSerializerOptions CompactJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// GET any Graph path as the user, for what the sources don't cover. Read-only by construction (GET, read-only scopes).
    /// Bodies come as text and times in UTC; JSON is compacted and its nextLink made relative, so it can be passed back as a path.
    /// </summary>
    public async Task<ApiResponse> ApiGetAsync(IConnectorSession session, string path, int maxChars, CancellationToken ct)
    {
        var url = ApiUrl(path);
        // $count and $search on directory objects need eventual consistency; it is harmless elsewhere.
        var eventual = url.Contains("$count", StringComparison.OrdinalIgnoreCase) || url.Contains("$search", StringComparison.OrdinalIgnoreCase);
        using var response = await SendAsync(session, url, ct, [.. PlainText, .. Utc], eventual);
        var type = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        if (!(type.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || type.Contains("json", StringComparison.OrdinalIgnoreCase) || type.Contains("xml", StringComparison.OrdinalIgnoreCase)))
        {
            var size = response.Content.Headers.ContentLength is { } length ? $", {FormatSize(length)}" : "";
            return new ApiResponse(type, $"Binary content ({type}{size}), not returned. For files, read_connected converts them to text and save_connected keeps them.");
        }
        var body = await response.Content.ReadAsStringAsync(ct);
        if (type.Contains("json", StringComparison.OrdinalIgnoreCase)) body = TidyJson(body);
        return body.Length <= maxChars
            ? new ApiResponse(type, body, false, body.Length)
            : new ApiResponse(type, body[..maxChars], true, body.Length);
    }

    /// <summary>
    /// A path relative to the Graph root (with or without a leading slash or version) as an absolute URL under the configured
    /// endpoint. Absolute URLs are only accepted when they point there (nextLinks), so a call can't send the token elsewhere.
    /// </summary>
    internal string ApiUrl(string path)
    {
        var p = path.Trim();
        if (p.StartsWith(Graph + "/", StringComparison.OrdinalIgnoreCase)) p = p[(Graph.Length + 1)..];
        else if (p.Contains("://", StringComparison.Ordinal))
            throw new ConnectorException(ConnectorErrorKind.BadRequest, $"Give a path relative to {Graph}, e.g. 'me/messages?$top=5'.");
        p = p.TrimStart('/');
        var version = Graph[(Graph.LastIndexOf('/') + 1)..] + "/";
        if (p.StartsWith(version, StringComparison.OrdinalIgnoreCase)) p = p[version.Length..];
        var route = p.Split('?', 2)[0];
        if (route.Length == 0 || route.Contains("..", StringComparison.Ordinal) || p.Contains('\\') || p.Contains('#') || p.Any(char.IsControl))
            throw new ConnectorException(ConnectorErrorKind.BadRequest, $"'{path}' is not a valid Microsoft Graph path.");
        var url = new Uri($"{Graph}/{p}");
        if (!new Uri(Graph + "/").IsBaseOf(url)) throw new ConnectorException(ConnectorErrorKind.BadRequest, $"'{path}' is outside {Graph}.");
        return url.AbsoluteUri;
    }

    /// <summary>Drops OData bookkeeping agents don't need and makes the nextLink a relative path.</summary>
    private string TidyJson(string body)
    {
        JsonNode? json;
        try { json = JsonNode.Parse(body); }
        catch (JsonException) { return body; }
        if (json is not JsonObject root) return body;
        root.Remove("@odata.context");
        if (root["value"] is JsonArray items)
            foreach (var item in items.OfType<JsonObject>()) item.Remove("@odata.etag");
        else root.Remove("@odata.etag");
        if (Str(root, "@odata.nextLink") is { } next && next.StartsWith(Graph + "/", StringComparison.OrdinalIgnoreCase))
            root["@odata.nextLink"] = next[(Graph.Length + 1)..];
        return root.ToJsonString(CompactJson);
    }

    // ------------------------------------------------------------------ HTTP

    private static readonly string[] Utc = ["outlook.timezone=\"UTC\""];
    private static readonly string[] PlainText = ["outlook.body-content-type=\"text\""];

    private async Task<JsonNode> GetJsonAsync(IConnectorSession session, string url, CancellationToken ct, params string[][] prefer)
    {
        using var response = await SendAsync(session, url, ct, prefer.SelectMany(p => p).ToArray());
        return await ReadJsonAsync(response, ct) ?? throw new ConnectorException(ConnectorErrorKind.Upstream, "Microsoft Graph returned an empty response.");
    }

    /// <summary>GET with the user's token: refreshes it once on 401 and waits once on throttling (429 / 503).</summary>
    private async Task<HttpResponseMessage> SendAsync(IConnectorSession session, string url, CancellationToken ct, string[] prefer, bool eventual = false)
    {
        var token = await session.AccessTokenAsync(false, ct);
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            foreach (var p in prefer) request.Headers.TryAddWithoutValidation("Prefer", p);
            if (eventual) request.Headers.TryAddWithoutValidation("ConsistencyLevel", "eventual");
            HttpResponseMessage response;
            try { response = await http.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
            catch (HttpRequestException e) { throw new ConnectorException(ConnectorErrorKind.Upstream, $"Microsoft Graph is unreachable: {e.Message}", e); }
            catch (TaskCanceledException e) when (!ct.IsCancellationRequested) { throw new ConnectorException(ConnectorErrorKind.Upstream, "Microsoft Graph timed out.", e); }

            if (response.IsSuccessStatusCode) return response;
            if (attempt == 0 && response.StatusCode == HttpStatusCode.Unauthorized)
            {
                response.Dispose();
                token = await session.AccessTokenAsync(true, ct);
                continue;
            }
            if (attempt == 0 && response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2);
                response.Dispose();
                await Task.Delay(wait > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : wait, ct);
                continue;
            }
            using (response)
            {
                var error = await ReadJsonAsync(response, ct);
                var message = error?["error"]?["message"]?.GetValue<string>() ?? response.ReasonPhrase ?? "request failed";
                log.LogInformation("Graph {Status} for {Url}: {Message}", (int)response.StatusCode, url.Split('?')[0], message);
                throw response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => new ConnectorException(ConnectorErrorKind.Reconnect, $"Microsoft rejected the sign-in: {message}"),
                    HttpStatusCode.Forbidden => new ConnectorException(ConnectorErrorKind.Forbidden, $"No permission ({message}). Connect again to grant it, or ask your admin."),
                    HttpStatusCode.NotFound => new ConnectorException(ConnectorErrorKind.NotFound, $"Not found: {message}"),
                    HttpStatusCode.BadRequest => new ConnectorException(ConnectorErrorKind.BadRequest, message),
                    _ => new ConnectorException(ConnectorErrorKind.Upstream, $"Microsoft Graph failed ({(int)response.StatusCode}): {message}"),
                };
            }
        }
    }

    private static async Task<JsonNode?> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    // ------------------------------------------------------------------ cursors

    /// <summary>Paging cursors wrap Graph's nextLink. Only links into the configured Graph endpoint are followed, so a cursor can't send the token elsewhere.</summary>
    private string? Cursor(string source, JsonNode json) =>
        Str(json, "@odata.nextLink") is { } next ? Pkce.Base64Url(Encoding.UTF8.GetBytes($"{source}|{next}")) : null;

    private (string Source, string Url) DecodeCursor(string cursor)
    {
        string raw;
        try { raw = Encoding.UTF8.GetString(Convert.FromBase64String(cursor.Replace('-', '+').Replace('_', '/').PadRight((cursor.Length + 3) / 4 * 4, '='))); }
        catch (FormatException) { throw new ConnectorException(ConnectorErrorKind.BadRequest, "Invalid cursor."); }
        var bar = raw.IndexOf('|');
        if (bar <= 0 || !raw[(bar + 1)..].StartsWith(Graph + "/", StringComparison.OrdinalIgnoreCase) || Sources.All(s => s.Id != raw[..bar]))
            throw new ConnectorException(ConnectorErrorKind.BadRequest, "Invalid cursor.");
        return (raw[..bar], raw[(bar + 1)..]);
    }

    // ------------------------------------------------------------------ helpers

    private static bool InRange(DateTime? date, ExternalQuery q) =>
        (q.Since is null || date >= q.Since) && (q.Until is null || date <= q.Until);

    private string SourceName(string id) => Sources.FirstOrDefault(s => s.Id == id)?.Name ?? id;

    private static IEnumerable<JsonNode> Values(JsonNode json) => (json["value"]?.AsArray() ?? []).OfType<JsonNode>();

    private static string? Str(JsonNode? node, string name) => node?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static long Number(JsonNode node) =>
        node is not JsonValue v ? 0 : v.TryGetValue<long>(out var l) ? l : v.TryGetValue<double>(out var d) ? (long)d : 0;

    private static DateTime? Date(JsonNode node, string name) =>
        Str(node, name) is { } s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    /// <summary>Graph's <c>dateTimeTimeZone</c>: requested in UTC (Prefer: outlook.timezone), To Do dates are UTC already.</summary>
    private static DateTime? GraphDateTime(JsonNode? node) =>
        Str(node, "dateTime") is { } s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private static string? Person(JsonNode? address, bool withAddress = false)
    {
        var name = Str(address, "name");
        var email = Str(address, "address");
        if (string.IsNullOrWhiteSpace(name)) return email;
        return withAddress && !string.IsNullOrWhiteSpace(email) && !name.Equals(email, StringComparison.OrdinalIgnoreCase) ? $"{name} <{email}>" : name;
    }

    private static string People(JsonNode? recipients) =>
        string.Join(", ", (recipients?.AsArray() ?? []).OfType<JsonNode>().Select(r => Person(r["emailAddress"], withAddress: true)).Where(p => p is not null));

    private static string Body(JsonNode item)
    {
        var content = item["body"]?["content"]?.GetValue<string>() ?? "";
        if (item["body"]?["contentType"]?.GetValue<string>() == "html") content = StripTags(content);
        content = content.ReplaceLineEndings("\n").Trim();
        return content.Length > 200_000 ? content[..200_000] + "\n\n[… truncated]" : content;
    }

    private static (string, string) Split(string id)
    {
        var bar = id.IndexOf('|');
        if (bar <= 0 || bar == id.Length - 1) throw new ConnectorException(ConnectorErrorKind.BadRequest, $"'{id}' is not a valid id.");
        return (id[..bar], id[(bar + 1)..]);
    }

    private static string[] Terms(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string? Clip(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = WhitespaceRegex().Replace(text, " ").Trim();
        return t.Length <= max ? t : t[..max].TrimEnd() + "…";
    }

    private static string Humanize(string camel) => CamelRegex().Replace(camel, " $1").ToLowerInvariant();

    private static string StripTags(string html) =>
        WebUtility.HtmlDecode(TagRegex().Replace(BlockRegex().Replace(html, "\n"), "")).ReplaceLineEndings("\n");

    private static string Tidy(string markdown) => BlankLinesRegex().Replace(markdown.ReplaceLineEndings("\n"), "\n\n").Trim() + "\n";

    private static string IsoZ(DateTime d) => d.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static string Query(params (string Key, string Value)[] pairs) =>
        string.Join('&', pairs.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024.0:0.#} MB"),
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex("([A-Z])")]
    private static partial Regex CamelRegex();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"<\s*(br|/p|/div|/li|/h[1-6]|/tr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankLinesRegex();

    [GeneratedRegex(@"^#{1,6}[ \t]+(.+)\n?")]
    private static partial Regex FirstLineRegex();
}
