using System.Security.Cryptography;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.Tokenizers;

namespace SixthSense.Core.AI;

/// <summary>
/// A model the Local provider can run: Google's EmbeddingGemma, int8, exported to ONNX. Its files are pinned to one
/// revision of their repositories and checked against their hashes.
/// </summary>
public sealed record LocalModel(string Name, int MaxTokens, IReadOnlyList<LocalModel.RemoteFile> Files)
{
    public sealed record RemoteFile(string Name, string Url, long Size, string Sha256);

    internal const string TokenizerFile = "tokenizer.model";
    internal const string OnnxFile = "model_quantized.onnx";

    /// <summary>EmbeddingGemma 2 (text model, 270M parameters; Apache 2.0). The default.</summary>
    public static readonly LocalModel EmbeddingGemma2 = new("embeddinggemma-2", 8192,
    [
        // The ONNX export has only tokenizer.json; Google's repository has the same tokenizer as a SentencePiece model.
        new(TokenizerFile, "https://huggingface.co/google/embeddinggemma-2/resolve/f9972ac22e696a105c482202646979e33e4b5a1e/tokenizer.model",
            4_689_013, "e594c8a90eb08d8bda498ff4747977dc827ae0c3c56b5c0d41a605a22d02ef03"),
        new(OnnxFile, "https://huggingface.co/onnx-community/embeddinggemma-2-ONNX/resolve/daa72c51243991dfcaf9f9137d2c573d8f7790c0/onnx/model_quantized.onnx",
            495_165, "d06edd601f851c633a2519304cbeb8dc6170d7ceb61b436625c17fb9b6e74953"),
        // The weights; model_quantized.onnx refers to this file by name, so it has to sit next to it.
        new("model_quantized.onnx_data", "https://huggingface.co/onnx-community/embeddinggemma-2-ONNX/resolve/daa72c51243991dfcaf9f9137d2c573d8f7790c0/onnx/model_quantized.onnx_data",
            313_724_928, "278a7ff1248c3618e4bd11a607fc54f7bdc7778854230f3956d3f86bd9db4f3b"),
    ]);

    /// <summary>The first EmbeddingGemma (300M parameters; Gemma terms of use).</summary>
    public static readonly LocalModel EmbeddingGemma = new("embeddinggemma-300m", 2048,
    [
        new(TokenizerFile, "https://huggingface.co/onnx-community/embeddinggemma-300m-ONNX/resolve/5090578d9565bb06545b4552f76e6bc2c93e4a66/tokenizer.model",
            4_689_074, "1299c11d7cf632ef3b4e11937501358ada021bbdf7c47638d13c0ee982f2e79c"),
        new(OnnxFile, "https://huggingface.co/onnx-community/embeddinggemma-300m-ONNX/resolve/5090578d9565bb06545b4552f76e6bc2c93e4a66/onnx/model_quantized.onnx",
            567_874, "172efde319fe1542dc41f31be6154910b05b78f7a861c265c4600eec906bd6d8"),
        new("model_quantized.onnx_data", "https://huggingface.co/onnx-community/embeddinggemma-300m-ONNX/resolve/5090578d9565bb06545b4552f76e6bc2c93e4a66/onnx/model_quantized.onnx_data",
            308_890_624, "705626e28e4c23c82ade34566b4197d97f534c12275fa406dfb71e9937d388c0"),
    ]);

    public static LocalModel Default => EmbeddingGemma2;
    public static IReadOnlyList<LocalModel> All { get; } = [EmbeddingGemma2, EmbeddingGemma];

    /// <summary>The model with this name; an empty name is the default.</summary>
    public static LocalModel? Find(string? name) =>
        string.IsNullOrWhiteSpace(name) ? Default : All.FirstOrDefault(m => string.Equals(m.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Where it is downloaded to: <c>~/.sixthsense/models/&lt;name&gt;</c>.</summary>
    public string CacheDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sixthsense", "models", Name);
}

/// <summary>
/// The built-in embedding model (<see cref="LocalModel"/>) run in-process with ONNX Runtime, so local knowledge gets
/// semantic search without an API key or a separate server. The model (~310 MB) is downloaded once to
/// <c>~/.sixthsense/models</c>, or loaded from a folder given as the endpoint. Until it is loaded, searches use
/// keywords only (<see cref="AiServices.EmbedQueryAsync"/>) and ingest waits for it.
/// </summary>
public sealed class LocalEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    // EmbeddingGemma is trained with task prompts: queries and documents are embedded differently.
    internal const string QueryPrompt = "task: search result | query: ";
    internal const string DocumentPrompt = "title: none | text: ";
    internal const string PurposeKey = "sixthsense.purpose";

    /// <summary>Options that mark the input as a search query (everything else is embedded as a document).</summary>
    public static EmbeddingGenerationOptions QueryOptions { get; } = new() { AdditionalProperties = new() { [PurposeKey] = "query" } };

    private const int BatchSize = 8;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    private readonly LocalModelSource source;
    private readonly ILogger logger;
    private readonly CancellationTokenSource disposed = new();
    private readonly SemaphoreSlim running = new(1, 1);
    private readonly Lock gate = new();
    private Task<LoadedModel> loading;
    private DateTime failedAt;

    public LocalEmbeddingGenerator(LocalModelSource source, ILogger logger)
    {
        this.source = source;
        this.logger = logger;
        loading = LoadAsync();
    }

    public LocalModel Model => source.Model;

    /// <summary>Whether the model is downloaded and loaded, so embedding doesn't have to wait for it.</summary>
    public bool IsReady => loading.IsCompletedSuccessfully;

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var model = await ModelAsync().WaitAsync(cancellationToken);
        var query = IsQuery(options);
        var inputs = values.Select(v => model.Encode(Prompt(v, query))).ToList();
        var vectors = new float[inputs.Count][];

        // Similar lengths go into one batch, so little of it is padding.
        var order = Enumerable.Range(0, inputs.Count).OrderBy(i => inputs[i].Length).ToList();
        await running.WaitAsync(cancellationToken);
        try
        {
            foreach (var batch in order.Chunk(BatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var embedded = await Task.Run(() => model.Run(batch.Select(i => inputs[i]).ToList()), cancellationToken);
                for (var j = 0; j < batch.Length; j++) vectors[batch[j]] = embedded[j];
            }
        }
        finally { running.Release(); }

        return new GeneratedEmbeddings<Embedding<float>>(vectors.Select(v => new Embedding<float>(v) { ModelId = Model.Name }))
        {
            Usage = new UsageDetails { InputTokenCount = inputs.Sum(i => (long)i.Length) },
        };
    }

    internal static bool IsQuery(EmbeddingGenerationOptions? options) =>
        options?.AdditionalProperties?.TryGetValue(PurposeKey, out var purpose) == true && purpose as string == "query";

    internal static string Prompt(string text, bool query) => (query ? QueryPrompt : DocumentPrompt) + text;

    /// <summary>The token ids the model sees for a text (tests compare them with the reference tokenizer).</summary>
    internal async Task<long[]> EncodeAsync(string text) => (await ModelAsync()).Encode(text);

    /// <summary>The loaded model; a failed load (offline, full disk) is retried by the next call after a minute.</summary>
    private Task<LoadedModel> ModelAsync()
    {
        lock (gate)
        {
            if (loading.IsFaulted && DateTime.UtcNow - failedAt > RetryAfter) loading = LoadAsync();
            return loading;
        }
    }

    private async Task<LoadedModel> LoadAsync()
    {
        try
        {
            var dir = await source.EnsureAsync(logger, disposed.Token);
            var model = await Task.Run(() => new LoadedModel(dir, Model.MaxTokens), disposed.Token);
            logger.LogInformation("Local embedding model {Model} loaded from {Dir}", Model.Name, dir);
            return model;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failedAt = DateTime.UtcNow;
            logger.LogError(ex, "Could not load the local embedding model {Model}; semantic search is off until it loads", Model.Name);
            throw;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
        disposed.Cancel();
        if (loading.IsCompletedSuccessfully) loading.Result.Dispose();
    }

    /// <summary>The ONNX session and tokenizer. <see cref="InferenceSession.Run(IReadOnlyCollection{NamedOnnxValue})"/> is thread-safe.</summary>
    private sealed class LoadedModel : IDisposable
    {
        private readonly InferenceSession session;
        private readonly SentencePieceTokenizer tokenizer;
        private readonly int maxTokens;
        private readonly List<(string Name, long[] Shape)> noMedia;

        public LoadedModel(string dir, int maxTokens)
        {
            this.maxTokens = maxTokens;
            using (var stream = File.OpenRead(Path.Combine(dir, LocalModel.TokenizerFile)))
                tokenizer = SentencePieceTokenizer.Create(stream, addBeginningOfSentence: false, addEndOfSentence: false);
            // Half the cores: embedding a large import shouldn't make the rest of the computer unresponsive.
            using var options = new SessionOptions { IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2) };
            session = new InferenceSession(Path.Combine(dir, LocalModel.OnnxFile), options);
            // EmbeddingGemma 2 also takes image, video and audio features: text alone passes none (zero rows).
            noMedia = session.InputMetadata.Where(i => i.Key is not ("input_ids" or "attention_mask"))
                .Select(i => (i.Key, i.Value.Dimensions.Select(d => d < 0 ? 0L : d).ToArray())).ToList();
        }

        /// <summary>&lt;bos&gt; text &lt;eos&gt;, cut to the model's context length.</summary>
        public long[] Encode(string text)
        {
            var ids = tokenizer.EncodeToIds(text, addBeginningOfSentence: false, addEndOfSentence: false, maxTokens - 2, out _, out _);
            var result = new long[ids.Count + 2];
            result[0] = tokenizer.BeginningOfSentenceId;
            for (var i = 0; i < ids.Count; i++) result[i + 1] = ids[i];
            result[^1] = tokenizer.EndOfSentenceId;
            return result;
        }

        public float[][] Run(IReadOnlyList<long[]> batch)
        {
            var length = batch.Max(b => b.Length);
            var ids = new long[batch.Count * length];
            var mask = new long[batch.Count * length];
            for (var i = 0; i < batch.Count; i++)
            {
                batch[i].CopyTo(ids, i * length);
                Array.Fill(mask, 1L, i * length, batch[i].Length);
            }
            long[] shape = [batch.Count, length];
            using var idsValue = OrtValue.CreateTensorValueFromMemory(ids, shape);
            using var maskValue = OrtValue.CreateTensorValueFromMemory(mask, shape);
            var inputs = new Dictionary<string, OrtValue> { ["input_ids"] = idsValue, ["attention_mask"] = maskValue };
            foreach (var (name, empty) in noMedia) inputs[name] = OrtValue.CreateTensorValueFromMemory(Array.Empty<float>(), empty);
            try
            {
                using var runOptions = new RunOptions();
                using var outputs = session.Run(runOptions, inputs, ["sentence_embedding"]);
                var flat = outputs[0].GetTensorDataAsSpan<float>();
                var dims = flat.Length / batch.Count;
                var vectors = new float[batch.Count][];
                for (var i = 0; i < batch.Count; i++) vectors[i] = VectorMath.Normalize(flat.Slice(i * dims, dims).ToArray());
                return vectors;
            }
            finally
            {
                foreach (var (name, _) in noMedia) inputs[name].Dispose();
            }
        }

        public void Dispose() => session.Dispose();
    }
}

/// <summary>
/// Where the local model's files come from: downloaded from Hugging Face into its <see cref="LocalModel.CacheDir"/>
/// and checked against the pinned hashes, or used as they are from a folder the user points to (offline installs).
/// An http(s) endpoint is a mirror serving the same file names (tokenizer.model, model_quantized.onnx, ...).
/// </summary>
public sealed class LocalModelSource(LocalModel model, string? endpoint, string? cacheDir = null)
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly string cacheDir = cacheDir ?? model.CacheDir;

    public LocalModel Model => model;

    /// <summary>The folder holding the model files, downloading the ones that are missing.</summary>
    public async Task<string> EnsureAsync(ILogger logger, CancellationToken ct)
    {
        if (Folder(endpoint) is { } dir)
        {
            var missing = model.Files.Where(f => !File.Exists(Path.Combine(dir, f.Name))).Select(f => f.Name).ToList();
            if (missing.Count > 0) throw new FileNotFoundException($"The local embedding model folder {dir} is missing {string.Join(", ", missing)}.");
            return dir;
        }

        var mirror = string.IsNullOrWhiteSpace(endpoint) ? null : new Uri(endpoint.TrimEnd('/') + "/");
        Directory.CreateDirectory(cacheDir);
        DeleteAbandonedDownloads();
        foreach (var file in model.Files)
        {
            var path = Path.Combine(cacheDir, file.Name);
            // A file is only moved into place after its hash matched, so the right size means it's complete.
            if (new FileInfo(path) is { Exists: true } existing && existing.Length == file.Size) continue;
            await DownloadAsync(mirror is null ? new Uri(file.Url) : new Uri(mirror, file.Name), file, path, logger, ct);
        }
        return cacheDir;
    }

    /// <summary>Partial downloads of a process that was stopped; a download in progress writes to its file all the time.</summary>
    private void DeleteAbandonedDownloads()
    {
        foreach (var part in new DirectoryInfo(cacheDir).EnumerateFiles("*.part"))
        {
            if (DateTime.UtcNow - part.LastWriteTimeUtc < TimeSpan.FromHours(1)) continue;
            try { part.Delete(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The endpoint as a local folder (a path or file: URI), or null for the default download or an http(s) mirror.</summary>
    internal static string? Folder(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return null;
        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") return null;
        return Path.GetFullPath(uri is { IsFile: true } ? uri.LocalPath : endpoint);
    }

    private static async Task DownloadAsync(Uri url, LocalModel.RemoteFile file, string path, ILogger logger, CancellationToken ct)
    {
        logger.LogInformation("Downloading the local embedding model: {File} ({Size:0} MB) from {Url}", file.Name, file.Size / 1e6, url);
        // Unique name: a second process (serve and mcp on the same computer) may be downloading the same file.
        var part = $"{path}.{Guid.NewGuid():N}.part";
        try
        {
            using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                await using var output = File.Create(part);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[1 << 20];
                long total = 0;
                var reported = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    hash.AppendData(buffer, 0, read);
                    total += read;
                    var percent = (int)(total * 100 / file.Size);
                    if (file.Size > 50_000_000 && percent / 10 > reported / 10 && percent < 100)
                    {
                        reported = percent;
                        logger.LogInformation("Downloading {File}: {Percent}%", file.Name, percent);
                    }
                }
                var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (total != file.Size || actual != file.Sha256)
                    throw new InvalidDataException($"{file.Name} from {url} doesn't match the expected model ({total} bytes, SHA-256 {actual}).");
            }
            try { File.Move(part, path, overwrite: true); }
            catch (IOException) when (new FileInfo(path) is { Exists: true } done && done.Length == file.Size) { /* the other process was first */ }
        }
        finally
        {
            try { File.Delete(part); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
