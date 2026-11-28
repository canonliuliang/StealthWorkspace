using StealthWorkspace.Models;

namespace StealthWorkspace.Services;

internal sealed class MediaPreviewReads : IDisposable
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, HashSet<MediaPreviewReads>> Readers = new();
    private static readonly HashSet<string> Removing = [];
    private readonly string _id;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal CancellationTokenSource Lifetime { get; }
    internal CancellationToken Token => Lifetime.Token;

    internal MediaPreviewReads(string id, CancellationToken parent)
    {
        _id = id;
        Lifetime = CancellationTokenSource.CreateLinkedTokenSource(parent);
        lock (Gate)
        {
            if (Removing.Contains(id)) Lifetime.Cancel();
            if (!Readers.TryGetValue(id, out var readers)) Readers.Add(id, readers = []);
            readers.Add(this);
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (Readers.TryGetValue(_id, out var readers) && readers.Remove(this) && readers.Count == 0) Readers.Remove(_id);
            Lifetime.Dispose();
            _closed.TrySetResult();
        }
    }

    // Called under the vault's serial mutation lease. A recycled card cannot
    // reacquire a file between draining its decoder and committing deletion.
    internal static async Task<IDisposable> DrainAsync(IReadOnlyList<VaultItem> items)
    {
        var ids = items.Select(i => i.Id).Distinct().ToArray();
        Task[] closed;
        lock (Gate)
        {
            Removing.UnionWith(ids);
            var readers = ids.Where(Readers.ContainsKey).SelectMany(id => Readers[id]).ToArray();
            foreach (var reader in readers) _ = reader.Lifetime.CancelAsync();
            closed = readers.Select(reader => reader._closed.Task).ToArray();
        }
        await Task.WhenAll(closed).ConfigureAwait(false);
        return new Removal(ids);
    }

    private sealed class Removal(string[] ids) : IDisposable
    {
        public void Dispose() { lock (Gate) Removing.ExceptWith(ids); }
    }
}
