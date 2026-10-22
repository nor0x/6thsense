using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SixthSense.Core.Connectors;
using SixthSense.Core.Gateway;
using SixthSense.Core.Storage;

namespace SixthSense.Gateway;

/// <summary>A problem with a gateway server, worded for the user (or the agent that called the tool).</summary>
public sealed class GatewayException(string message, bool needsSignIn = false) : Exception(message)
{
    public bool NeedsSignIn { get; } = needsSignIn;
}

/// <summary>
/// SixthSense as a gateway between agents and the MCP servers a user added: connects to them (remote over HTTP, or as a local
/// command when SixthSense runs on the user's computer), keeps the connections open while they are used, lists their tools
/// under SixthSense's own MCP endpoint and forwards calls with the user's credentials. Credentials never reach the agent.
/// </summary>
public sealed class McpGateway : IAsyncDisposable
{
    public const string Separator = "__";
    public const string DefaultTokenEnvVar = "MS365_MCP_OAUTH_TOKEN";
    /// <summary>Longest tool name handed to agents (some model APIs allow no more).</summary>
    private const int MaxToolName = 64;

    private readonly McpServerStore _store;
    private readonly ConnectorService _connectors;
    private readonly GatewayOptions _options;
    private readonly GatewayHttp _http;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<(string User, string Id), Pooled> _pool = new();
    private readonly ConcurrentDictionary<(string User, string Id), SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<string, PendingSignIn> _signIns = new();
    private readonly ConcurrentDictionary<(string User, string Id), byte> _refreshing = new();
    private readonly Timer _sweeper;

    public McpGateway(McpServerStore store, ConnectorService connectors, IOptions<GatewayOptions> options, IOptions<StorageOptions> storage,
        GatewayHttp http, ILoggerFactory loggers)
    {
        _store = store;
        _connectors = connectors;
        _options = options.Value;
        _http = http;
        _loggers = loggers;
        _log = loggers.CreateLogger<McpGateway>();
        LocalCommandsAllowed = storage.Value.IsLocal;
        _sweeper = new Timer(_ => _ = SweepAsync(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>Servers may be local commands only when SixthSense runs on the user's own computer.</summary>
    public bool LocalCommandsAllowed { get; }

    private bool AllowPrivateNetworks => _options.AllowPrivateNetworks ?? LocalCommandsAllowed;

    public McpServerStore Store => _store;

    // ------------------------------------------------------------------ tools

    /// <summary>A server's tools as last listed (empty if never).</summary>
    public static IReadOnlyList<Tool> CachedTools(McpServerRecord r)
    {
        if (r.ToolsJson is null) return [];
        try { return JsonSerializer.Deserialize<List<Tool>>(r.ToolsJson, McpJsonUtilities.DefaultOptions) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>The name agents see for a server's tool: <c>&lt;server&gt;__&lt;tool&gt;</c>, safe characters, at most 64 long.</summary>
    public static string ExposedName(string serverId, string tool)
    {
        var safe = new string(tool.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
        var name = serverId + Separator + safe;
        if (name.Length <= MaxToolName && safe == tool) return name;
        // Shortened or changed names get a hash of the original, so two tools never collide.
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tool)))[..6];
        var room = MaxToolName - serverId.Length - Separator.Length - 7;
        return $"{serverId}{Separator}{(safe.Length > room ? safe[..room] : safe)}_{hash}";
    }

    /// <summary>The tools of the user's enabled servers that are exposed directly, renamed and labelled for agents.</summary>
    public IReadOnlyList<Tool> ListTools(string userKey)
    {
        var tools = new List<Tool>();
        foreach (var r in _store.List(userKey).Where(r => r.Config.Enabled))
        {
            // Keep lists fresh without making agents wait: never listed or older than six hours → list again in the background.
            if (r.ToolsUtc is null || r.ToolsUtc < DateTime.UtcNow.AddHours(-6)) RefreshInBackground(userKey, r.Config.Id);
            if (r.Config.Exposure != McpExposure.Tools) continue;
            foreach (var t in CachedTools(r).Where(t => !r.Config.DisabledTools.Contains(t.Name)))
                tools.Add(Expose(r.Config, t));
        }
        return tools;
    }

    private static Tool Expose(McpServerConfig server, Tool t) => new()
    {
        Name = ExposedName(server.Id, t.Name),
        Title = t.Title is null ? null : $"{t.Title} ({server.Name})",
        Description = $"[{server.Name}] {t.Description}".TrimEnd(),
        InputSchema = t.InputSchema,
        OutputSchema = t.OutputSchema,
        Annotations = t.Annotations,
    };

    /// <summary>The server and original tool name behind a name from <see cref="ListTools"/>.</summary>
    public (McpServerRecord Server, string Tool)? Resolve(string userKey, string exposedName)
    {
        var split = exposedName.IndexOf(Separator, StringComparison.Ordinal);
        if (split <= 0) return null;
        if (_store.Get(userKey, exposedName[..split]) is not { } r) return null;
        var tool = CachedTools(r).FirstOrDefault(t => ExposedName(r.Config.Id, t.Name) == exposedName)?.Name;
        return (r, tool ?? exposedName[(split + Separator.Length)..]);
    }

    /// <summary>Forwards a tool call. Failures come back as error results the agent can read, never as exceptions.</summary>
    public async Task<CallToolResult> CallAsync(string userKey, string serverId, string tool, IDictionary<string, JsonElement>? arguments, CancellationToken ct)
    {
        if (_store.Get(userKey, serverId) is not { } r) return Error($"No MCP server '{serverId}'. list_mcp_servers shows the user's servers.");
        if (!r.Config.Enabled) return Error($"{r.Config.Name} is turned off in SixthSense.");
        if (r.Config.DisabledTools.Contains(tool)) return Error($"The user turned off '{tool}' of {r.Config.Name} in SixthSense.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, _options.CallTimeoutSeconds)));
        for (var attempt = 0; ; attempt++)
        {
            Pooled pooled;
            try { pooled = await GetClientAsync(userKey, serverId, timeout.Token); }
            catch (GatewayException e)
            {
                _store.SetError(userKey, serverId, e.Message);
                return Error(e.Message);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Error($"{r.Config.Name} didn't answer in time."); }

            try
            {
                var result = await pooled.Client.CallToolAsync(new CallToolRequestParams { Name = tool, Arguments = arguments }, timeout.Token);
                if (r.LastError is not null) _store.SetError(userKey, serverId, null);
                return result;
            }
            catch (McpProtocolException e)
            {
                // The server answered (unknown tool, bad arguments, …): the connection is fine.
                return Error($"{r.Config.Name}: {e.Message}");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Error($"{r.Config.Name} didn't answer within {_options.CallTimeoutSeconds} seconds.");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await DropAsync(userKey, serverId, pooled);
                if (attempt == 0 && FindGatewayException(e) is null) continue; // the connection broke: reconnect once
                var message = Describe(r.Config, e, pooled.Stderr);
                _store.SetError(userKey, serverId, message);
                return Error(message);
            }
        }
    }

    /// <summary>Connects (again) and stores the server's current tool list.</summary>
    public async Task<McpServerRecord> RefreshAsync(string userKey, string serverId, CancellationToken ct)
    {
        try
        {
            var pooled = await GetClientAsync(userKey, serverId, ct, reconnect: true);
            await StoreToolsAsync(userKey, serverId, pooled, ct);
        }
        catch (GatewayException e)
        {
            _store.SetError(userKey, serverId, e.Message);
        }
        return _store.Get(userKey, serverId) ?? throw new GatewayException($"No MCP server '{serverId}'.");
    }

    private async Task StoreToolsAsync(string userKey, string serverId, Pooled pooled, CancellationToken ct)
    {
        IList<McpClientTool> tools;
        try { tools = await pooled.Client.ListToolsAsync(cancellationToken: ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await DropAsync(userKey, serverId, pooled);
            throw new GatewayException("Couldn't list its tools: " + Describe(null, e, pooled.Stderr));
        }
        _store.SetTools(userKey, serverId, JsonSerializer.Serialize(tools.Select(t => t.ProtocolTool).ToList(), McpJsonUtilities.DefaultOptions));
    }

    private void RefreshInBackground(string userKey, string serverId)
    {
        if (!_refreshing.TryAdd((userKey, serverId), 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                await RefreshAsync(userKey, serverId, timeout.Token);
            }
            catch (Exception e) { _log.LogInformation("Refreshing MCP server {Server} failed: {Error}", serverId, e.Message); }
            finally { _refreshing.TryRemove((userKey, serverId), out _); }
        });
    }

    /// <summary>Closes the connection (and stops a local server's process), e.g. after the server was changed or deleted.</summary>
    public async Task ForgetAsync(string userKey, string serverId)
    {
        if (_pool.TryRemove((userKey, serverId), out var p)) await p.DisposeAsync();
    }

    // ------------------------------------------------------------------ OAuth sign-in

    /// <summary>
    /// Starts signing in to a server that uses OAuth. Returns the URL to send the user to, or null when the stored sign-in
    /// still works. The server sends the browser back to <paramref name="redirectUri"/> (see <see cref="CompleteSignInAsync"/>).
    /// </summary>
    public async Task<string?> StartSignInAsync(string userKey, string serverId, string redirectUri, string returnTo, CancellationToken ct)
    {
        if (_store.GetWithSecrets(userKey, serverId) is not { } entry) throw new GatewayException($"No MCP server '{serverId}'.");
        if (entry.Record.Config.Auth != McpAuthKind.OAuth) throw new GatewayException($"{entry.Record.Config.Name} doesn't use a sign-in.");
        await ForgetAsync(userKey, serverId);
        // A dynamically registered client belongs to its redirect URI: another address needs a new registration.
        if (entry.Secrets.OAuthRedirectUri != redirectUri)
            _store.UpdateSecrets(userKey, serverId, s => { s.OAuthRedirectUri = redirectUri; s.OAuthTokens = null; });
        var (record, secrets) = _store.GetWithSecrets(userKey, serverId)!.Value;

        var signIn = new PendingSignIn(userKey, serverId, returnTo);
        var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        signIn.Connected = Task.Run(async () =>
        {
            try
            {
                var pooled = await ConnectAsync(userKey, record.Config, secrets, null, signIn, lifetime.Token);
                pooled.Version = ConnectionVersion(record.Config, _store.GetWithSecrets(userKey, serverId)?.Secrets ?? secrets);
                await StoreToolsAsync(userKey, serverId, pooled, lifetime.Token);
                if (_pool.TryRemove((userKey, serverId), out var old)) await old.DisposeAsync();
                _pool[(userKey, serverId)] = pooled;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _store.SetError(userKey, serverId, Describe(record.Config, e, null));
                throw;
            }
            finally { lifetime.Dispose(); }
        });

        var first = await Task.WhenAny(signIn.AuthorizationUrl.Task, signIn.Connected, Task.Delay(TimeSpan.FromSeconds(30), ct));
        if (first == signIn.AuthorizationUrl.Task)
        {
            var url = signIn.AuthorizationUrl.Task.Result;
            var state = QueryHelpers.ParseQuery(url.Query).TryGetValue("state", out var s) ? s.ToString() : "";
            if (state.Length == 0) throw new GatewayException("The server's sign-in has no state parameter.");
            foreach (var (key, old) in _signIns.Where(x => x.Value.Expired).ToList()) _signIns.TryRemove(key, out _);
            _signIns[state] = signIn;
            return url.AbsoluteUri;
        }
        if (first == signIn.Connected)
        {
            try { await signIn.Connected; }
            catch (Exception e) when (e is not OperationCanceledException) { throw new GatewayException(Describe(record.Config, e, null)); }
            return null; // the stored tokens still work
        }
        lifetime.Cancel();
        throw new GatewayException($"{record.Config.Name} didn't start a sign-in within 30 seconds.");
    }

    /// <summary>The server sent the browser back: hands the code to the waiting connection and waits for it to finish.</summary>
    /// <returns>Where to send the user, the server id when it worked, or what went wrong.</returns>
    public async Task<(string ReturnTo, string? ServerId, string? Error)> CompleteSignInAsync(string userKey, string? code, string? state, string? iss, string? error, string? errorDescription)
    {
        if (string.IsNullOrEmpty(state) || !_signIns.TryRemove(state, out var signIn) || signIn.Expired)
            return ("", null, "This sign-in expired or was already used. Sign in again.");
        if (signIn.UserKey != userKey)
        {
            signIn.Result.TrySetException(new GatewayException("Signed in from another account."));
            return (signIn.ReturnTo, null, "This sign-in was started from another account. Sign in again.");
        }
        if (error is not null || string.IsNullOrEmpty(code))
        {
            var message = error == "access_denied" ? "Sign-in was cancelled." : (errorDescription ?? error ?? "The server sent no authorization code.").Split('\n')[0].Trim();
            signIn.Result.TrySetException(new GatewayException(message));
            return (signIn.ReturnTo, null, message);
        }
        signIn.Result.TrySetResult(new AuthorizationResult { Code = code, State = state, Iss = iss });
        try
        {
            await signIn.Connected!.WaitAsync(TimeSpan.FromSeconds(60));
            return (signIn.ReturnTo, signIn.ServerId, null);
        }
        catch (Exception e)
        {
            return (signIn.ReturnTo, null, FindGatewayException(e)?.Message ?? e.Message);
        }
    }

    private sealed class PendingSignIn(string userKey, string serverId, string returnTo)
    {
        public string UserKey { get; } = userKey;
        public string ServerId { get; } = serverId;
        public string ReturnTo { get; } = returnTo;
        public DateTime ExpiresUtc { get; } = DateTime.UtcNow.AddMinutes(15);
        public bool Expired => DateTime.UtcNow > ExpiresUtc;
        public TaskCompletionSource<Uri> AuthorizationUrl { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<AuthorizationResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Connected { get; set; }

        public async Task<AuthorizationResult> HandleAsync(AuthorizationCallbackContext context, CancellationToken ct)
        {
            AuthorizationUrl.TrySetResult(context.AuthorizationUri);
            return await Result.Task.WaitAsync(ct);
        }
    }

    /// <summary>Keeps a server's OAuth tokens (and its registered client) encrypted with the server's other secrets.</summary>
    private sealed class StoredTokens(McpServerStore store, string userKey, string serverId) : ITokenCache
    {
        public ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
        {
            store.UpdateSecrets(userKey, serverId, s => s.OAuthTokens = JsonSerializer.Serialize(tokens));
            return ValueTask.CompletedTask;
        }

        public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
        {
            var json = store.GetWithSecrets(userKey, serverId)?.Secrets.OAuthTokens;
            return ValueTask.FromResult(json is null ? null : JsonSerializer.Deserialize<TokenContainer>(json));
        }
    }

    // ------------------------------------------------------------------ connections

    private sealed class Pooled(McpClient client, StderrTail? stderr) : IAsyncDisposable
    {
        public McpClient Client { get; } = client;
        public StderrTail? Stderr { get; } = stderr;
        public string Version { get; set; } = "";
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;

        public async ValueTask DisposeAsync()
        {
            try { await Client.DisposeAsync(); }
            catch { /* already gone */ }
        }
    }

    /// <summary>The last lines a local server wrote to stderr, to explain why it failed.</summary>
    private sealed class StderrTail
    {
        private readonly Queue<string> _lines = new();
        public void Add(string line)
        {
            lock (_lines)
            {
                _lines.Enqueue(line.Length > 300 ? line[..300] + "…" : line);
                while (_lines.Count > 15) _lines.Dequeue();
            }
        }
        public override string ToString()
        {
            lock (_lines) return string.Join("\n", _lines);
        }
    }

    private async Task<Pooled> GetClientAsync(string userKey, string serverId, CancellationToken ct, bool reconnect = false)
    {
        var key = (userKey, serverId);
        var entry = _store.GetWithSecrets(userKey, serverId) ?? throw new GatewayException($"No MCP server '{serverId}'.");
        var (record, secrets) = entry;
        if (!record.Config.Enabled) throw new GatewayException($"{record.Config.Name} is turned off in SixthSense.");
        // A local command gets the Microsoft token when it starts: a refreshed token means restarting it.
        string? token = null;
        if (record.Config is { Transport: McpTransportKind.Stdio, Auth: McpAuthKind.Microsoft })
            token = await MicrosoftTokenAsync(userKey, record.Config, ct);
        var version = ConnectionVersion(record.Config, secrets) + (token is null ? "" : ":" + Hash(token));

        if (!reconnect && _pool.TryGetValue(key, out var current) && current.Version == version)
        {
            current.LastUsedUtc = DateTime.UtcNow;
            return current;
        }
        var gate = _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!reconnect && _pool.TryGetValue(key, out current) && current.Version == version)
            {
                current.LastUsedUtc = DateTime.UtcNow;
                return current;
            }
            if (_pool.TryRemove(key, out var stale)) await stale.DisposeAsync();
            var pooled = await ConnectAsync(userKey, record.Config, secrets, token, null, ct);
            pooled.Version = version;
            _pool[key] = pooled;
            return pooled;
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Identifies what a connection was made with: where the server is, how it signs in and the secrets the user entered.
    /// Its name, whether tools are listed or on demand, and which tools are off don't need a new connection.
    /// </summary>
    public static string ConnectionVersion(McpServerConfig c, McpServerSecrets s) => Hash(JsonSerializer.Serialize(new
    {
        c.Transport, c.Url, c.Command, c.Args, c.WorkingDirectory, c.Auth, c.TokenEnvVar, c.OAuthClientId, c.OAuthScopes,
        Headers = s.Headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase).ToList(),
        Env = s.Env.OrderBy(e => e.Key, StringComparer.Ordinal).ToList(),
        s.OAuthClientSecret,
        s.OAuthRedirectUri,
    }));

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    private async Task DropAsync(string userKey, string serverId, Pooled pooled)
    {
        if (_pool.TryGetValue((userKey, serverId), out var current) && ReferenceEquals(current, pooled))
            _pool.TryRemove(new KeyValuePair<(string, string), Pooled>((userKey, serverId), pooled));
        await pooled.DisposeAsync();
    }

    private async Task<string> MicrosoftTokenAsync(string userKey, McpServerConfig server, CancellationToken ct)
    {
        try { return await _connectors.GetAccessTokenAsync(userKey, MicrosoftGraphConnector.ConnectorId, ct); }
        catch (ConnectorException e) { throw new GatewayException($"{server.Name} uses your Microsoft 365 connection: {e.Message}"); }
    }

    private async Task<Pooled> ConnectAsync(string userKey, McpServerConfig server, McpServerSecrets secrets, string? microsoftToken, PendingSignIn? signIn, CancellationToken ct)
    {
        IClientTransport transport;
        StderrTail? stderr = null;
        if (server.Transport == McpTransportKind.Stdio)
        {
            if (!LocalCommandsAllowed) throw new GatewayException("Local commands only run when SixthSense runs on your computer (sixthsense serve).");
            if (string.IsNullOrWhiteSpace(server.Command)) throw new GatewayException($"{server.Name} has no command.");
            stderr = new StderrTail();
            var env = new Dictionary<string, string>(secrets.Env);
            if (microsoftToken is not null) env[string.IsNullOrWhiteSpace(server.TokenEnvVar) ? DefaultTokenEnvVar : server.TokenEnvVar] = microsoftToken;
            transport = new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = server.Id,
                Command = server.Command,
                Arguments = server.Args,
                WorkingDirectory = string.IsNullOrWhiteSpace(server.WorkingDirectory) ? null : server.WorkingDirectory,
                EnvironmentVariables = env,
                StandardErrorLines = stderr.Add,
                ShutdownTimeout = TimeSpan.FromSeconds(5),
            }, _loggers);
        }
        else
        {
            if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var endpoint)) throw new GatewayException($"{server.Name} has no valid URL.");
            var handler = _http.CreateHandler(AllowPrivateNetworks);
            if (server.Auth == McpAuthKind.Microsoft)
                handler = new BearerHandler(token => MicrosoftTokenAsync(userKey, server, token)) { InnerHandler = handler };
            var options = new HttpClientTransportOptions
            {
                Endpoint = endpoint,
                Name = server.Id,
                TransportMode = HttpTransportMode.AutoDetect,
                ConnectionTimeout = TimeSpan.FromSeconds(30),
            };
            if (server.Auth == McpAuthKind.Headers && secrets.Headers.Count > 0) options.AdditionalHeaders = new Dictionary<string, string>(secrets.Headers);
            if (server.Auth == McpAuthKind.OAuth) options.OAuth = OAuth(userKey, server, secrets, signIn);
            transport = new HttpClientTransport(options, new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, _loggers, ownsHttpClient: true);
        }

        try
        {
            var client = await McpClient.CreateAsync(transport, new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "SixthSense gateway", Version = typeof(McpGateway).Assembly.GetName().Version?.ToString() ?? "1.0" },
            }, _loggers, ct);
            return new Pooled(client, stderr);
        }
        catch (Exception e) when (e is not OperationCanceledException || FindGatewayException(e) is not null)
        {
            throw new GatewayException(Describe(server, e, stderr), FindGatewayException(e)?.NeedsSignIn ?? false);
        }
    }

    private ClientOAuthOptions OAuth(string userKey, McpServerConfig server, McpServerSecrets secrets, PendingSignIn? signIn) => new()
    {
        RedirectUri = new Uri(secrets.OAuthRedirectUri ?? "http://localhost/api/v1/mcp-servers/oauth/callback"),
        ClientId = string.IsNullOrWhiteSpace(server.OAuthClientId) ? null : server.OAuthClientId,
        ClientSecret = string.IsNullOrWhiteSpace(secrets.OAuthClientSecret) ? null : secrets.OAuthClientSecret,
        Scopes = string.IsNullOrWhiteSpace(server.OAuthScopes) ? null : server.OAuthScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries),
        DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = "SixthSense" },
        TokenCache = new StoredTokens(_store, userKey, server.Id),
        // Outside a sign-in nobody can open the browser: the user has to sign in again from the app.
        AuthorizationCallbackHandler = signIn is not null
            ? signIn.HandleAsync
            : (_, _) => throw new GatewayException($"{server.Name} needs you to sign in (again) in SixthSense under MCP servers.", needsSignIn: true),
    };

    /// <summary>Adds the user's current Microsoft access token to every request.</summary>
    private sealed class BearerHandler(Func<CancellationToken, Task<string>> token) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await token(cancellationToken));
            return await base.SendAsync(request, cancellationToken);
        }
    }

    private static GatewayException? FindGatewayException(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is GatewayException g) return g;
            if (e is AggregateException a && a.InnerExceptions.Select(FindGatewayException).FirstOrDefault(x => x is not null) is { } inner) return inner;
        }
        return null;
    }

    /// <summary>A failure in words: the innermost useful message, plus what a local server last printed.</summary>
    private static string Describe(McpServerConfig? server, Exception e, StderrTail? stderr)
    {
        if (FindGatewayException(e) is { } g) return g.Message;
        var messages = new List<string>();
        for (var x = e; x is not null; x = x.InnerException)
            if (!string.IsNullOrWhiteSpace(x.Message) && !messages.Any(m => m.Contains(x.Message, StringComparison.Ordinal))) messages.Add(x.Message.Trim());
        var text = (server is null ? "" : $"Couldn't reach {server.Name}: ") + string.Join(" → ", messages.Take(3));
        if (stderr?.ToString() is { Length: > 0 } output) text += $"\nIts last output:\n{output}";
        return text;
    }

    private static CallToolResult Error(string message) => new() { Content = [new TextContentBlock { Text = message }], IsError = true };

    // ------------------------------------------------------------------ housekeeping

    private async Task SweepAsync()
    {
        var idle = DateTime.UtcNow.AddMinutes(-Math.Max(1, _options.IdleMinutes));
        foreach (var (key, pooled) in _pool.Where(p => p.Value.LastUsedUtc < idle).ToList())
            if (_pool.TryRemove(new KeyValuePair<(string, string), Pooled>(key, pooled))) await pooled.DisposeAsync();
        foreach (var (state, _) in _signIns.Where(s => s.Value.Expired).ToList()) _signIns.TryRemove(state, out _);
    }

    public async ValueTask DisposeAsync()
    {
        await _sweeper.DisposeAsync();
        foreach (var pooled in _pool.Values) await pooled.DisposeAsync();
        _pool.Clear();
    }
}
