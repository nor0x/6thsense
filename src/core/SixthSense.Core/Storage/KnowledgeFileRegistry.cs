using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace SixthSense.Core.Storage;

public sealed class StorageOptions
{
    /// <summary>Local mode: the single knowledge file every request uses.</summary>
    public string? LocalFile { get; set; }

    /// <summary>Hosted mode: directory holding one <c>{userId}.db</c> per user.</summary>
    public string Root { get; set; } = "data/users";

    public bool IsLocal => !string.IsNullOrWhiteSpace(LocalFile);
}

/// <summary>Resolves a user key to that user's open <see cref="KnowledgeStore"/>.</summary>
public sealed partial class KnowledgeFileRegistry(IOptions<StorageOptions> options, IOptions<ActivityOptions>? activity = null) : IAsyncDisposable
{
    public const string LocalUser = "local";

    private readonly ConcurrentDictionary<string, Lazy<Task<KnowledgeStore>>> _stores = new();
    private readonly StorageOptions _options = options.Value;

    [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$")]
    private static partial Regex SafeKey();

    public Task<KnowledgeStore> GetAsync(string userKey)
    {
        var path = ResolvePath(userKey);
        return _stores.GetOrAdd(path, p => new Lazy<Task<KnowledgeStore>>(() => KnowledgeStore.OpenAsync(p, activity?.Value))).Value;
    }

    /// <summary>Stores that are currently open, keyed by user.</summary>
    public IEnumerable<string> OpenUsers => _stores.Keys;

    public string ResolvePath(string userKey)
    {
        if (_options.IsLocal) return Path.GetFullPath(_options.LocalFile!);
        if (!SafeKey().IsMatch(userKey)) throw new ArgumentException("Invalid user key.", nameof(userKey));
        return Path.GetFullPath(Path.Combine(_options.Root, userKey + ".db"));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var lazy in _stores.Values)
            if (lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully)
                await lazy.Value.Result.DisposeAsync();
        _stores.Clear();
    }
}
