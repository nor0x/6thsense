using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SixthSense.Api.Tests;

/// <summary>
/// Microsoft's sign-in (token endpoint) and the parts of Microsoft Graph the connector uses, in memory.
/// Tokens are checked, so expiry, refresh and revocation can be tested.
/// </summary>
public sealed class FakeMicrosoft : HttpMessageHandler
{
    public const string Authority = "https://login.test";
    public const string Graph = "https://graph.test/v1.0";
    public const string Code = "good-code";

    private int _issued;
    private readonly HashSet<string> _validAccess = [];
    private readonly HashSet<string> _validRefresh = [];
    private readonly object _gate = new();

    /// <summary>Form of every token request (authorization code and refresh).</summary>
    public List<Dictionary<string, string>> TokenRequests { get; } = [];
    /// <summary>Path and query of every Graph request.</summary>
    public List<string> GraphRequests { get; } = [];
    /// <summary>Requests to anything other than the sign-in and Graph (there should be none).</summary>
    public List<string> ElsewhereRequests { get; } = [];
    /// <summary>Prefer and ConsistencyLevel headers of every Graph request, as "prefer | consistency".</summary>
    public List<string> GraphHeaders { get; } = [];
    /// <summary>Sources (path prefixes) that answer 403, as if a permission was missing.</summary>
    public HashSet<string> Forbidden { get; } = [];

    /// <summary>
    /// Behave like a personal Microsoft account (Outlook.com, OneDrive personal): no <c>mail</c> on the profile, OneDrive
    /// ids like <c>D4648F06C91D9D3D!103</c>, no "recent" files list, property restrictions in mail $search ignored,
    /// OneNote and To Do $filter rejected.
    /// </summary>
    public bool Personal { get; set; }

    private string DriveId => Personal ? "d4648f06c91d9d3d" : "drive-1";
    private string FileId => Personal ? "D4648F06C91D9D3D!103" : "file-1";

    public string MailBody { get; set; } = "Hi Ada,\n\nthe Q3 budget is attached. Marketing is 12% over.\n\nBob";

    /// <summary>Makes every token issued so far invalid; with <paramref name="refresh"/> the refresh tokens too (revoked sign-in).</summary>
    public void ExpireTokens(bool refresh = false)
    {
        lock (_gate)
        {
            _validAccess.Clear();
            if (refresh) _validRefresh.Clear();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!;
        if (url.AbsoluteUri.StartsWith(Authority + "/common/oauth2/v2.0/token", StringComparison.Ordinal))
            return Token(await request.Content!.ReadAsStringAsync(ct));
        if (!url.AbsoluteUri.StartsWith(Graph + "/", StringComparison.Ordinal))
        {
            lock (_gate) ElsewhereRequests.Add(url.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        var path = Uri.UnescapeDataString(url.AbsolutePath["/v1.0".Length..]);
        var query = Uri.UnescapeDataString(url.Query);
        lock (_gate)
        {
            GraphRequests.Add(path + query);
            GraphHeaders.Add($"{string.Join(", ", request.Headers.TryGetValues("Prefer", out var p) ? p : [])} | {string.Join(", ", request.Headers.TryGetValues("ConsistencyLevel", out var c) ? c : [])}");
        }
        var token = request.Headers.Authorization?.Parameter;
        lock (_gate)
            if (token is null || !_validAccess.Contains(token))
                return Json(HttpStatusCode.Unauthorized, new { error = new { code = "InvalidAuthenticationToken", message = "Access token has expired." } });
        if (Forbidden.Any(f => path.StartsWith(f, StringComparison.Ordinal)))
            return Json(HttpStatusCode.Forbidden, new { error = new { code = "ErrorAccessDenied", message = "Access is denied." } });
        return Route(path, query);
    }

    private HttpResponseMessage Token(string body)
    {
        var form = body.Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
        lock (_gate)
        {
            TokenRequests.Add(form);
            var ok = form["grant_type"] switch
            {
                "authorization_code" => form.GetValueOrDefault("code") == Code && form.ContainsKey("code_verifier"),
                "refresh_token" => _validRefresh.Remove(form.GetValueOrDefault("refresh_token") ?? ""),
                _ => false,
            };
            if (!ok) return Json(HttpStatusCode.BadRequest, new { error = "invalid_grant", error_description = "AADSTS70000: The provided grant has expired.\r\nTrace ID: 123" });
            var n = ++_issued;
            _validAccess.Add($"at-{n}");
            _validRefresh.Add($"rt-{n}");
            return Json(HttpStatusCode.OK, new { token_type = "Bearer", access_token = $"at-{n}", refresh_token = $"rt-{n}", expires_in = 3600, scope = form["scope"] });
        }
    }

    private HttpResponseMessage Route(string path, string query)
    {
        if (Personal)
        {
            if (path == "/me") return Json(new { displayName = "Ada Lovelace", mail = (string?)null, userPrincipalName = "ada@outlook.com" });
            if (path == "/me/drive/recent") return Json(HttpStatusCode.Gone, new { error = new { code = "gone", message = "This API is no longer available." } });
            if (path == "/me/drive/root/children") return Json(new { value = new object[] { new { id = "folder-1", name = "Documents", folder = new { childCount = 3 } }, File() } });
            if (path == "/me/messages" && query.Contains("$search=") && query.Contains(':')) return Json(new { value = Array.Empty<object>() });
            if (path is "/me/onenote/pages" or "/me/todo/lists/list-1/tasks" && query.Contains("$filter="))
                return Json(HttpStatusCode.BadRequest, new { error = new { code = "20129", message = "The filter query is not supported." } });
        }
        if (path == $"/drives/{DriveId}/items/{FileId}") return Json(File());
        if (path == $"/drives/{DriveId}/items/{FileId}/content")
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("# Launch plan\n\nShip the beta on **November 3**.\n")) };
        switch (path)
        {
            case "/me":
                return Json(new { displayName = "Ada Lovelace", mail = "ada@contoso.com", userPrincipalName = "ada@contoso.com" });
            case "/me/mailFolders/inbox/messages":
                return Json(new JsonObject
                {
                    ["@odata.context"] = $"{Graph}/$metadata#users('ada')/messages(subject,isRead)",
                    ["value"] = new JsonArray(new JsonObject { ["@odata.etag"] = "W/\"abc\"", ["id"] = "msg-1", ["subject"] = "Q3 budget review", ["isRead"] = false }),
                    ["@odata.nextLink"] = $"{Graph}/me/mailFolders/inbox/messages?$skip=1",
                });
            case "/users/$count":
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("42", Encoding.UTF8, "text/plain") };
            case "/me/messages":
                return Json(new JsonObject { ["value"] = new JsonArray(Message()), ["@odata.nextLink"] = $"{Graph}/me/messages?$skiptoken=page2" });
            case "/me/messages/msg-1":
                return Json(Message(full: true));
            case "/me/messages/msg-1/attachments":
                return Json(new { value = new[] { new { name = "budget.xlsx", size = 2048 } } });
            case "/me/calendarView":
                return Json(new { value = new[] { Event() } });
            case "/me/events/evt-1":
                return Json(Event(full: true));
            case "/me/drive/recent":
            case "/me/drive/root/search(q='plan')":
                return Json(new { value = new object[] { File(), new { id = "folder-1", name = "Projects", folder = new { childCount = 3 } } } });
            case "/me/onenote/pages":
                return Json(new { value = new[] { Page() } });
            case "/me/onenote/pages/page-1":
                return Json(Page());
            case "/me/onenote/pages/page-1/content":
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html><body><h1>Reading list</h1><p>Gödel, Escher, Bach</p></body></html>", Encoding.UTF8, "text/html") };
            case "/me/todo/lists":
                return Json(new { value = new[] { new { id = "list-1", displayName = "Work" } } });
            case "/me/todo/lists/list-1":
                return Json(new { id = "list-1", displayName = "Work" });
            case "/me/todo/lists/list-1/tasks":
                return Json(new { value = new[] { Task() } });
            case "/me/todo/lists/list-1/tasks/task-1":
                return Json(Task(full: true));
        }
        return Json(HttpStatusCode.NotFound, new { error = new { code = "itemNotFound", message = $"{path} not found" } });
    }

    private JsonObject Message(bool full = false)
    {
        var m = new JsonObject
        {
            ["id"] = "msg-1",
            ["subject"] = "Q3 budget review",
            ["from"] = new JsonObject { ["emailAddress"] = new JsonObject { ["name"] = "Bob Smith", ["address"] = "bob@contoso.com" } },
            ["receivedDateTime"] = "2026-10-12T14:03:00Z",
            ["bodyPreview"] = "Hi Ada, the Q3 budget is attached.",
            ["webLink"] = "https://outlook.test/mail/msg-1",
            ["hasAttachments"] = true,
        };
        if (full)
        {
            m["toRecipients"] = new JsonArray(new JsonObject { ["emailAddress"] = new JsonObject { ["name"] = "Ada Lovelace", ["address"] = "ada@contoso.com" } });
            m["body"] = new JsonObject { ["contentType"] = "text", ["content"] = MailBody };
        }
        return m;
    }

    private static JsonObject Event(bool full = false)
    {
        var e = new JsonObject
        {
            ["id"] = "evt-1",
            ["subject"] = "Budget planning",
            ["start"] = new JsonObject { ["dateTime"] = "2026-10-20T09:00:00.0000000", ["timeZone"] = "UTC" },
            ["end"] = new JsonObject { ["dateTime"] = "2026-10-20T10:00:00.0000000", ["timeZone"] = "UTC" },
            ["isAllDay"] = false,
            ["location"] = new JsonObject { ["displayName"] = "Room 4" },
            ["organizer"] = new JsonObject { ["emailAddress"] = new JsonObject { ["name"] = "Bob Smith", ["address"] = "bob@contoso.com" } },
            ["attendees"] = new JsonArray(new JsonObject
            {
                ["emailAddress"] = new JsonObject { ["name"] = "Ada Lovelace", ["address"] = "ada@contoso.com" },
                ["status"] = new JsonObject { ["response"] = "accepted" },
            }),
            ["bodyPreview"] = "Agenda: Q4 numbers",
            ["webLink"] = "https://outlook.test/calendar/evt-1",
        };
        if (full) e["body"] = new JsonObject { ["contentType"] = "text", ["content"] = "Agenda: Q4 numbers" };
        return e;
    }

    private object File() => new
    {
        id = FileId,
        name = "Launch plan.md",
        size = 1234,
        webUrl = "https://onedrive.test/file-1",
        lastModifiedDateTime = "2026-10-01T08:00:00Z",
        file = new { mimeType = "text/markdown" },
        parentReference = new { driveId = DriveId, path = Personal ? "/drive/root:" : "/drive/root:/Projects" },
        lastModifiedBy = new { user = new { displayName = "Ada Lovelace" } },
    };

    private static object Page() => new
    {
        id = "page-1",
        title = "Reading list",
        lastModifiedDateTime = "2026-09-30T18:00:00Z",
        links = new { oneNoteWebUrl = new { href = "https://onenote.test/page-1" } },
        parentNotebook = new { displayName = "Personal" },
        parentSection = new { displayName = "Books" },
    };

    private static JsonObject Task(bool full = false)
    {
        var t = new JsonObject
        {
            ["id"] = "task-1",
            ["title"] = "Send budget feedback",
            ["status"] = "notStarted",
            ["importance"] = "high",
            ["dueDateTime"] = new JsonObject { ["dateTime"] = "2026-10-22T00:00:00.0000000", ["timeZone"] = "UTC" },
            ["lastModifiedDateTime"] = "2026-10-13T10:00:00Z",
            ["body"] = new JsonObject { ["contentType"] = "text", ["content"] = "Marketing line items" },
        };
        if (full) t["checklistItems"] = new JsonArray(new JsonObject { ["displayName"] = "Read the sheet", ["isChecked"] = true });
        return t;
    }

    private static HttpResponseMessage Json(object body) => Json(HttpStatusCode.OK, body);

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}
