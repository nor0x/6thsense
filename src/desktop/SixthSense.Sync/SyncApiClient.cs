using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace SixthSense.Sync;

public sealed class SyncApiException(HttpStatusCode status, string code, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>Client for <c>/api/v1/sync</c> on a local (<c>sixthsense serve</c>) or hosted server.</summary>
public sealed class SyncApiClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;

    public Uri BaseUrl { get; }

    public SyncApiClient(Uri baseUrl, string? apiKey, HttpMessageHandler? handler = null)
    {
        BaseUrl = baseUrl;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.BaseAddress = new Uri(baseUrl, "/api/v1/sync/");
        _http.Timeout = TimeSpan.FromMinutes(10);
        if (!string.IsNullOrEmpty(apiKey)) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SixthSense-Desktop", "1.0"));
    }

    public async Task<SyncTree> GetTreeAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("tree", ct);
        await EnsureAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<SyncTree>(Json, ct))!;
    }

    /// <summary>Long-polls until the tree differs from <paramref name="version"/> (or the server's wait times out).</summary>
    public async Task<SyncWaitResponse> WaitAsync(string? version, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync($"wait?version={Uri.EscapeDataString(version ?? "")}", ct);
        await EnsureAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<SyncWaitResponse>(Json, ct))!;
    }

    public async Task<byte[]> DownloadAsync(string id, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync($"items/{Uri.EscapeDataString(id)}/content", ct);
        await EnsureAsync(response, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task<SyncItem> UploadAsync(string filePath, string? hint, string clientId, CancellationToken ct = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var form = new MultipartFormDataContent
        {
            { new StreamContent(stream), "file", System.IO.Path.GetFileName(filePath) },
            { new StringContent(clientId), "clientId" },
        };
        if (hint is not null) form.Add(new StringContent(hint), "hint");
        using var response = await _http.PostAsync("items", form, ct);
        await EnsureAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<SyncItem>(Json, ct))!;
    }

    public async Task<SyncItem> ReplaceContentAsync(string id, string filePath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var form = new MultipartFormDataContent { { new StreamContent(stream), "file", System.IO.Path.GetFileName(filePath) } };
        using var response = await _http.PutAsync($"items/{Uri.EscapeDataString(id)}/content", form, ct);
        await EnsureAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<SyncItem>(Json, ct))!;
    }

    /// <summary>Move (<paramref name="parentId"/>) and/or rename. Moving a file to the root asks the server to file it again.</summary>
    public async Task<SyncItem> PatchAsync(string id, string? parentId, string? name, CancellationToken ct = default)
    {
        using var response = await _http.PatchAsJsonAsync($"items/{Uri.EscapeDataString(id)}", new { parentId, name }, Json, ct);
        await EnsureAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<SyncItem>(Json, ct))!;
    }

    public async Task<SyncItem> CreateFolderAsync(string parentId, string name, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("folders", new { parentId, name }, Json, ct);
        await EnsureAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<SyncItem>(Json, ct))!;
    }

    public async Task DeleteAsync(string id, bool recursive, CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync($"items/{Uri.EscapeDataString(id)}?recursive={(recursive ? "true" : "false")}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return; // already gone
        await EnsureAsync(response, ct);
    }

    private static async Task EnsureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync(ct);
        SyncError? error = null;
        try { error = JsonSerializer.Deserialize<SyncError>(body, Json); } catch (JsonException) { }
        throw new SyncApiException(response.StatusCode, error?.Code ?? response.StatusCode.ToString(),
            error?.Message ?? (body.Length > 0 ? body : response.ReasonPhrase ?? "Request failed."));
    }

    public void Dispose() => _http.Dispose();
}
