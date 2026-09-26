using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SixthSense.Core.Storage;
using SixthSense.Core.Topics;

namespace SixthSense.Core.Ingest;

public enum IngestJobKind { Note, Reindex, Reorganize }

public sealed record IngestJob(string UserKey, IngestJobKind Kind, Guid NoteId = default, bool Force = false);

public sealed record IngestStatus(int Pending, bool Reorganizing, DateTime? LastCompletedUtc, string? LastError);

/// <summary>Background work queue for ingest and reorganization, shared by all users.</summary>
public sealed class IngestQueue
{
    private readonly Channel<IngestJob> _channel = Channel.CreateUnbounded<IngestJob>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<string, UserState> _state = new();

    internal sealed class UserState
    {
        public int Pending;
        public volatile bool Reorganizing;
        public DateTime? LastCompletedUtc;
        public string? LastError;
        public readonly ConcurrentDictionary<Guid, byte> QueuedNotes = new();
    }

    internal ChannelReader<IngestJob> Reader => _channel.Reader;
    internal UserState State(string userKey) => _state.GetOrAdd(userKey, _ => new UserState());

    public void EnqueueNote(string userKey, Guid noteId, bool force = false)
    {
        var st = State(userKey);
        if (!force && !st.QueuedNotes.TryAdd(noteId, 0)) return; // already waiting
        Interlocked.Increment(ref st.Pending);
        _channel.Writer.TryWrite(new IngestJob(userKey, IngestJobKind.Note, noteId, force));
    }

    /// <summary>Re-processes every note whose ingest is missing or outdated (or all with <paramref name="force"/>).</summary>
    public void EnqueueReindex(string userKey, bool force = false)
    {
        Interlocked.Increment(ref State(userKey).Pending);
        _channel.Writer.TryWrite(new IngestJob(userKey, IngestJobKind.Reindex, Force: force));
    }

    public void EnqueueReorganize(string userKey)
    {
        Interlocked.Increment(ref State(userKey).Pending);
        _channel.Writer.TryWrite(new IngestJob(userKey, IngestJobKind.Reorganize));
    }

    public IngestStatus GetStatus(string userKey)
    {
        var st = State(userKey);
        return new IngestStatus(Math.Max(0, st.Pending), st.Reorganizing, st.LastCompletedUtc, st.LastError);
    }
}

public sealed class IngestWorker(
    IngestQueue queue,
    KnowledgeFileRegistry registry,
    IngestPipeline pipeline,
    TopicService topics,
    ILogger<IngestWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in queue.Reader.ReadAllAsync(stoppingToken))
        {
            var st = queue.State(job.UserKey);
            try
            {
                var store = await registry.GetAsync(job.UserKey);
                switch (job.Kind)
                {
                    case IngestJobKind.Note:
                        st.QueuedNotes.TryRemove(job.NoteId, out _);
                        await pipeline.ProcessNoteAsync(store, job.NoteId, job.Force, stoppingToken);
                        break;
                    case IngestJobKind.Reindex:
                        var snapshot = await store.GetSnapshotAsync(stoppingToken);
                        foreach (var id in snapshot.Notes.Keys) queue.EnqueueNote(job.UserKey, id, job.Force);
                        break;
                    case IngestJobKind.Reorganize:
                        st.Reorganizing = true;
                        try { await topics.ReorganizeAsync(store, stoppingToken); }
                        finally { st.Reorganizing = false; }
                        break;
                }
                st.LastError = null;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                st.LastError = ex.Message;
                logger.LogError(ex, "Ingest job {Kind} failed for {User}", job.Kind, job.UserKey);
            }

            st.LastCompletedUtc = DateTime.UtcNow;
            if (Interlocked.Decrement(ref st.Pending) == 0 && job.Kind == IngestJobKind.Note)
                await MaybeReorganizeAsync(job.UserKey, stoppingToken);
        }
    }

    /// <summary>Once a user's queue drains, reorganize automatically when many notes are unsorted.</summary>
    private async Task MaybeReorganizeAsync(string userKey, CancellationToken ct)
    {
        try
        {
            var store = await registry.GetAsync(userKey);
            if (await topics.ShouldReorganizeAsync(store, ct)) queue.EnqueueReorganize(userKey);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not evaluate reorganization for {User}", userKey);
        }
    }
}
