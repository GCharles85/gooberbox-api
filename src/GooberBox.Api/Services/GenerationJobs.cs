using System.Collections.Concurrent;

namespace GooberBox.Api.Services;

// In-memory registry of in-flight video generations (see migration/video-generation.md, Tier A).
// Jobs are keyed by a client-supplied id so generation survives the client disconnecting/reloading
// (the token is NOT the HTTP request's RequestAborted) and can be cancelled from a separate request.
// In-memory only: lost on API restart (acceptable for a single-instance deployment).
public class GenerationJobs(IHostApplicationLifetime lifetime)
{
    public enum State { Running, Done, Error, Canceled }

    private sealed record Entry(CancellationTokenSource Cts, State Status, string? UploadId, string? Error, DateTime Updated);

    private readonly ConcurrentDictionary<string, Entry> _jobs = new();
    private static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan RetainFinished = TimeSpan.FromMinutes(15);

    // Register a job and return a cancellation token tied to app shutdown + a hard max duration —
    // deliberately NOT the HTTP request, so a client disconnect/reload does not kill the generation.
    public CancellationToken Register(string jobId)
    {
        Sweep();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        cts.CancelAfter(MaxDuration);
        if (_jobs.TryRemove(jobId, out var old)) old.Cts.Dispose();
        _jobs[jobId] = new Entry(cts, State.Running, null, null, DateTime.UtcNow);
        return cts.Token;
    }

    public void Complete(string jobId, string uploadId) =>
        Update(jobId, e => e with { Status = State.Done, UploadId = uploadId, Updated = DateTime.UtcNow });

    public void Fail(string jobId, string error) =>
        Update(jobId, e => e with { Status = State.Error, Error = error, Updated = DateTime.UtcNow });

    public void MarkCanceled(string jobId) =>
        Update(jobId, e => e with { Status = State.Canceled, Updated = DateTime.UtcNow });

    // Cancel a running job (cancels its token, which also kills the ffmpeg process). Returns whether found.
    public bool Cancel(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var e)) return false;
        try { e.Cts.Cancel(); } catch { /* already disposed */ }
        return true;
    }

    // { status, uploadId?, error? } — "unknown" if we have no record (e.g. after an API restart).
    public object Status(string jobId) =>
        _jobs.TryGetValue(jobId, out var e)
            ? new { status = e.Status.ToString().ToLowerInvariant(), uploadId = e.UploadId, error = e.Error }
            : new { status = "unknown" };

    private void Update(string jobId, Func<Entry, Entry> change)
    {
        if (_jobs.TryGetValue(jobId, out var e)) _jobs[jobId] = change(e);
    }

    private void Sweep()
    {
        var cutoff = DateTime.UtcNow - RetainFinished;
        foreach (var (id, e) in _jobs)
            if (e.Status != State.Running && e.Updated < cutoff && _jobs.TryRemove(id, out var removed))
                removed.Cts.Dispose();
    }
}
