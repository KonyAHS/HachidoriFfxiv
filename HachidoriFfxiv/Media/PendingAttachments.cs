namespace HachidoriFfxiv.Media;

/// <summary>
/// Card media that is still being added after its note was saved. Work for one note runs in order, so two
/// updates never overwrite each other's fields, and callers can wait before they open the note in Anki.
/// </summary>
public sealed class PendingAttachments
{
    private readonly Dictionary<long, Task> pending = [];

    public int Count { get { lock (pending) return pending.Count; } }

    /// <summary>Starts <paramref name="work"/> after any earlier work for the same note. It never throws to the caller.</summary>
    public Task Run(long noteId, Func<Task> work)
    {
        Task next;
        lock (pending)
        {
            var previous = pending.GetValueOrDefault(noteId, Task.CompletedTask);
            next = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                try { await work().ConfigureAwait(false); }
                catch (Exception ex) { DiagnosticLog.Write("anki", $"Background work for note {noteId} failed: {ex.Message}", DiagLevel.Warn); }
            });
            pending[noteId] = next;
        }
        _ = next.ContinueWith(done => { lock (pending) if (pending.GetValueOrDefault(noteId) == done) pending.Remove(noteId); }, TaskScheduler.Default);
        return next;
    }

    /// <summary>Waits for the notes' media, but no longer than <paramref name="limit"/>. Returns false on a timeout.</summary>
    public async Task<bool> WaitAsync(IEnumerable<long> noteIds, TimeSpan limit)
    {
        Task[] tasks;
        lock (pending) tasks = noteIds.Distinct().Select(id => pending.GetValueOrDefault(id)).OfType<Task>().ToArray();
        if (tasks.Length == 0) return true;
        var all = Task.WhenAll(tasks);
        return await Task.WhenAny(all, Task.Delay(limit)).ConfigureAwait(false) == all;
    }
}
