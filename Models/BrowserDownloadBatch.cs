using StealthWorkspace.Services;

namespace StealthWorkspace.Models;

// Only the unlocked session owns a receipt. Its saved IDs identify vault items
// even after the ordinary download list trims older rows or an item is renamed.
public sealed class BrowserDownloadBatch
{
    private readonly record struct MemberState(CollectionOutcome Outcome, bool CanRetry);
    private readonly Dictionary<BrowserDownloadItem, MemberState> _states = [];
    private readonly HashSet<string> _savedIds = new(StringComparer.Ordinal);
    private readonly int[] _counts = new int[Enum.GetValues<CollectionOutcome>().Length];
    private SettingsService.BookmarkSession? _workspace = SettingsService.Instance.ActiveBookmarkSession;
    internal string Id { get; } = Guid.NewGuid().ToString("N");
    public string Title { get; private set; }
    internal IReadOnlyList<BrowserDownloadItem> Members { get; private set; }
    internal IReadOnlySet<string> SavedIds => _savedIds;
    internal int TotalCount => Members.Count;
    internal int NewCount => _counts[(int)CollectionOutcome.New];
    internal int ExistingCount => _counts[(int)CollectionOutcome.Existing];
    internal int FailedCount => _counts[(int)CollectionOutcome.Failed];
    internal int CancelledCount => _counts[(int)CollectionOutcome.Cancelled];
    internal int PendingCount => _counts[(int)CollectionOutcome.Pending];
    internal int RetryableCount { get; private set; }
    internal bool IsCurrent => BrowserDownloadPath.IsCurrentWorkspace(_workspace);
    internal event Action? Changed;

    internal BrowserDownloadBatch(IReadOnlyList<BrowserDownloadItem> members)
    {
        Members = members.ToArray();
        Title = $"{DateTime.Now:HH:mm} · {TotalCount} 项 · {Members[0].FileName}";
        foreach (var item in Members)
        {
            var state = new MemberState(item.Outcome, item.CanRetryVault);
            _states.Add(item, state);
            _counts[(int)state.Outcome]++;
            if (state.CanRetry) RetryableCount++;
            if (item.SavedVaultId != null) _savedIds.Add(item.SavedVaultId);
            item.OutcomeChanged += UpdateMember;
        }
    }

    internal bool Contains(BrowserDownloadItem item) => _states.ContainsKey(item);

    private void UpdateMember(BrowserDownloadItem item)
    {
        if (!_states.TryGetValue(item, out var previous)) return;
        var state = new MemberState(item.Outcome, item.CanRetryVault);
        if (previous == state) return;
        _states[item] = state;
        _counts[(int)previous.Outcome]--;
        _counts[(int)state.Outcome]++;
        if (previous.CanRetry != state.CanRetry) RetryableCount += state.CanRetry ? 1 : -1;
        if (item.SavedVaultId != null) _savedIds.Add(item.SavedVaultId);
        Changed?.Invoke();
    }

    internal string Summary
    {
        get
        {
            List<string> parts = [];
            if (NewCount > 0) parts.Add($"新存 {NewCount}");
            if (ExistingCount > 0) parts.Add($"已有 {ExistingCount}");
            if (FailedCount > 0) parts.Add($"失败 {FailedCount}");
            if (CancelledCount > 0) parts.Add($"已取消 {CancelledCount}");
            if (PendingCount > 0) parts.Add($"待处理 {PendingCount}");
            return string.Join(" · ", parts);
        }
    }

    internal int RetryFailed()
    {
        if (!IsCurrent || RetryableCount == 0) return 0;
        int count = 0;
        BrowserDownloads.BatchChanges(() =>
        {
            foreach (var item in Members)
            {
                if (!item.CanRetryVault) continue;
                item.TogglePauseResume();
                if (item.IsQueued) count++;
            }
        });
        return count;
    }

    internal bool OpenInVault()
    {
        if (!IsCurrent || _savedIds.Count == 0 || MainWindow.Current is not { } window) return false;
        window.ReturnToVault(new VaultViewState("", 0, null, BatchId: Id));
        return true;
    }

    internal void Clear()
    {
        foreach (var item in Members) item.OutcomeChanged -= UpdateMember;
        _workspace = null;
        Members = [];
        Title = "";
        _states.Clear();
        _savedIds.Clear();
        Array.Clear(_counts);
        RetryableCount = 0;
        Changed?.Invoke();
        Changed = null;
    }

    public override string ToString() => Title;
}
