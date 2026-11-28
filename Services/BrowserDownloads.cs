using Microsoft.Web.WebView2.Core;
using StealthWorkspace.Models;

namespace StealthWorkspace.Services;

/// <summary>UI-thread session history shared by every tab. No download URLs are persisted.</summary>
internal static class BrowserDownloads
{
    internal static ObservableRangeCollection<BrowserDownloadItem> Items { get; } = new();
    internal static ObservableRangeCollection<BrowserDownloadBatch> Batches { get; } = new();
    private static readonly Queue<BrowserDownloadItem> Waiting = new();
    private static readonly HashSet<BrowserDownloadItem> WaitingSet = new();
    private static int _batchDepth;
    private static bool _draining;
    internal static bool QueuePaused { get; private set; }
    internal static int PendingCount { get; private set; }
    internal static event Action? PendingCountChanged;

    internal static void RefreshPendingCount()
    {
        if (_batchDepth != 0) return;
        int count = Items.Count(i => i.IsPending);
        if (PendingCount == count) return;
        PendingCount = count;
        PendingCountChanged?.Invoke();
    }

    internal static void BatchChanges(Action change)
    {
        _batchDepth++;
        try { change(); }
        finally { _batchDepth--; RefreshPendingCount(); }
    }

    internal static BrowserDownloadItem Add(CoreWebView2DownloadOperation operation, string path, Action wakeOwner,
        string displayName, BrowserDownloadStaging? staging)
    {
        var item = new BrowserDownloadItem(operation, path, wakeOwner, displayName, staging);
        Items.Insert(0, item);
        RefreshPendingCount();
        TrimFinished();
        return item;
    }

    internal static void AddResources(IReadOnlyList<BrowserDownloadItem> added)
    {
        Items.Reconcile([.. added, .. Items]);
        RefreshPendingCount();
        TrimFinished();
    }

    internal static BrowserDownloadBatch? AddBatch(IReadOnlyList<BrowserDownloadItem> members, bool reusedTasksOnly)
    {
        if (members.Count < 2) return null;
        if (reusedTasksOnly)
        {
            // Re-selecting exactly the same pending jobs should not retain another
            // copy of a large receipt or duplicate its live subscriptions.
            var same = Batches.FirstOrDefault(b => b.IsCurrent && b.TotalCount == members.Count && members.All(b.Contains));
            if (same != null)
            {
                int index = Batches.IndexOf(same);
                if (index > 0) Batches.Move(index, 0);
                return same;
            }
        }
        var batch = new BrowserDownloadBatch(members);
        Batches.Insert(0, batch);
        TrimBatchHistory();
        return batch;
    }

    internal static BrowserDownloadBatch? FindBatch(string id) =>
        Batches.FirstOrDefault(batch => batch.Id == id && batch.IsCurrent);

    private static void TrimBatchHistory()
    {
        // A receipt remains available while any transfer or retry needs it.
        foreach (var batch in Batches.Where(b => b.PendingCount == 0 && b.RetryableCount == 0).Skip(16).ToArray())
        {
            batch.Clear();
            Batches.Remove(batch);
        }
    }

    private static void TrimFinished()
    {
        TrimBatchHistory();
        if (Items.Count <= 200) return;
        var excess = Items.Where(i => i.CanClearRecord && !i.CanRetryVault).Skip(200).ToHashSet();
        if (excess.Count == 0) return;
        foreach (var item in excess) item.Forget();
        Items.Reconcile(Items.Where(i => !excess.Contains(i)).ToList());
    }

    internal static void ToggleQueuePause()
    {
        QueuePaused = !QueuePaused;
        PendingCountChanged?.Invoke();
        if (!QueuePaused) _ = DrainAsync();
    }

    internal static void Schedule(BrowserDownloadItem item)
    {
        if (WaitingSet.Add(item)) Waiting.Enqueue(item);
        _ = DrainAsync();
    }

    private static async Task DrainAsync()
    {
        if (_draining || QueuePaused) return;
        _draining = true;
        try
        {
            await Task.Yield();
            while (!QueuePaused && Waiting.TryPeek(out var next))
            {
                if (!next.IsQueued || !Items.Contains(next)) { WaitingSet.Remove(Waiting.Dequeue()); continue; }
                if (VaultWork.Current is { } other) { await other.Completion; continue; }
                WaitingSet.Remove(Waiting.Dequeue());
                using var work = VaultWork.TryBegin("下载入库");
                if (work == null) { next.Forget(); continue; }
                await next.RunQueuedAsync(work);
            }
        }
        finally { _draining = false; TrimFinished(); }
    }

    internal static void ClearFinished()
    {
        foreach (var batch in Batches.Where(b => b.PendingCount == 0).ToArray())
        {
            batch.Clear();
            Batches.Remove(batch);
        }
        // Preserve failed members of an active batch so its retry action still works.
        var keep = Batches.SelectMany(b => b.Members).Where(i => i.CanRetryVault).ToHashSet();
        var finished = Items.Where(i => i.CanClearRecord && !keep.Contains(i)).ToHashSet();
        foreach (var item in finished) item.Forget();
        Items.Reconcile(Items.Where(i => !finished.Contains(i)).ToList());
    }

    internal static void EndSession()
    {
        foreach (var batch in Batches.ToArray()) batch.Clear();
        Batches.Clear();
        BatchChanges(() =>
        {
            foreach (var item in Items.ToArray())
            {
                try { if (item.IsPending) item.Cancel(); }
                catch (Exception ex) { AppLog.Warn("Cancel session download: " + ex.GetType().Name); }
                item.Forget();
                item.Detach("会话已结束");
            }
            Items.Clear();
            Waiting.Clear();
            WaitingSet.Clear();
            QueuePaused = false;
        });
    }
}
