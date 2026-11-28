using Microsoft.UI.Xaml;
using StealthWorkspace.Services;

namespace StealthWorkspace.Models;

internal sealed record VaultDownloadResult(VaultItem Item, bool IsDuplicate, bool UsedFallback = false,
    bool IsDisplayedVersion = false, bool HasVersionChoice = false, bool HasDeclaredOriginal = false);
internal delegate Task<VaultDownloadResult> VaultTransfer(IProgress<double> progress, CancellationToken token);
internal enum CollectionOutcome { Pending, New, Existing, Failed, Cancelled }

public sealed partial class BrowserDownloadItem
{
    private const string UnavailablePageMessage = "来源页面已关闭或改变，请在新页面重新选择";
    private enum VaultPhase { Queued, Writing, Stopping, Paused, Failed, Finished }
    private VaultPhase? _phase;
    private VaultTransfer? _transfer;
    private readonly BrowserDownloadStaging? _staging;
    private CancellationTokenRegistration _sourceRegistration;
    private CancellationToken _sourceLifetime;
    private CancellationTokenSource? _attempt;
    private bool _pauseRequested;
    private string? _stopReason;
    private bool _sourceUnavailable;
    private bool _duplicate;
    private string? _vaultId;
    private bool _forgotten;
    public Visibility VaultVisibility => _vaultId != null ? Visibility.Visible : Visibility.Collapsed;
    internal bool IsVaultPending => _phase is VaultPhase.Queued or VaultPhase.Writing or VaultPhase.Stopping or VaultPhase.Paused;
    internal bool IsQueued => _phase == VaultPhase.Queued;
    internal bool UsesStaging => _staging != null;
    internal bool CanRetryVault => _phase == VaultPhase.Failed && _transfer != null && !_forgotten && !_sourceLifetime.IsCancellationRequested;
    internal string? SavedVaultId => _vaultId;
    internal CollectionOutcome Outcome => _phase switch
    {
        VaultPhase.Failed => CollectionOutcome.Failed,
        VaultPhase.Finished when IsCompleted => _duplicate ? CollectionOutcome.Existing : CollectionOutcome.New,
        VaultPhase.Finished => _sourceUnavailable ? CollectionOutcome.Failed : CollectionOutcome.Cancelled,
        _ => CollectionOutcome.Pending
    };
    internal event Action<BrowserDownloadItem>? OutcomeChanged;

    internal BrowserDownloadItem(string name) => FileName = name;

    internal void QueueForVault(VaultTransfer transfer, CancellationToken sourceLifetime)
    {
        _transfer = transfer;
        _sourceLifetime = sourceLifetime;
        IsRunning = CanResume = IsCompleted = false;
        SetPhase(VaultPhase.Queued, "等待加密收藏");
        _sourceRegistration = sourceLifetime.Register(() => StopVaultTransfer(UnavailablePageMessage, sourceExpired: true));
        if (IsQueued) BrowserDownloads.Schedule(this);
    }

    internal void MarkSourceUnavailable()
    {
        _sourceUnavailable = true;
        FinishVaultTransfer(UnavailablePageMessage);
    }

    internal void QueueCompletedAttachment(string? site)
    {
        if (_staging == null || _phase.HasValue || !IsCompleted || _forgotten) return;
        QueueForVault(async (progress, token) =>
        {
            if (_completedIdentity is not { } identity) throw new IOException("无法读取已接收的文件。");
            using var input = _staging.OpenCompleted(identity);
            var (item, duplicate) = await VaultService.Instance.ImportWebResourceAsync(input, FileName, site, progress, token, allowEmpty: true);
            return new(item, duplicate);
        }, CancellationToken.None);
    }

    internal async Task RunQueuedAsync(VaultWork work)
    {
        if (!IsQueued || _transfer == null) return;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(work.Token);
        _attempt = attempt;
        Percent = 0;
        SetPhase(VaultPhase.Writing, "正在读取并加密");
        var progress = new Progress<double>(fraction =>
        {
            if (_attempt != attempt || _phase != VaultPhase.Writing || !double.IsFinite(fraction)) return;
            int percent = (int)Math.Clamp(fraction * 100, 0, 99);
            if (!IsIndeterminate && percent <= Percent) return;
            Percent = percent;
            IsIndeterminate = false;
            work.Report(fraction);
            PropertyChanged?.Invoke(this, new(string.Empty));
        });
        try
        {
            var result = await _transfer(progress, attempt.Token);
            // The index commit wins a late pause/cancel. The durable item can be opened immediately.
            _vaultId = result.Item.Id;
            _duplicate = result.IsDuplicate;
            if (!result.IsDuplicate) FileName = result.Item.OriginalFileName;
            bool cleaned = _staging == null || await _staging.ReleaseAsync();
            string detail = result.IsDuplicate ? "媒体库已有相同内容" : "已加密存入媒体库";
            if (result.HasVersionChoice || result.UsedFallback)
                detail += result switch
                {
                    { IsDisplayedVersion: true } => " · 使用页面显示版本",
                    { UsedFallback: true } => " · 已保存网页提供的备用版本",
                    { HasDeclaredOriginal: true } => " · 已保存网页提供的原件",
                    _ => " · 已保存网页提供的版本"
                };
            if (result.IsDuplicate && FileName != result.Item.OriginalFileName) detail += $" · 库内文件「{result.Item.OriginalFileName}」";
            if (!cleaned) detail += " · 临时文件待清理";
            IsCompleted = true;
            Percent = 100;
            FinishVaultTransfer(detail);
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested || _stopReason != null)
        {
            if (_pauseRequested && _stopReason == null && !work.Token.IsCancellationRequested)
                SetPhase(VaultPhase.Paused, "已暂停 · 继续时由开头重新读取");
            else FinishVaultTransfer(_stopReason ?? "会话已结束");
        }
        catch (Exception ex)
        {
            if (_stopReason != null) FinishVaultTransfer(_stopReason);
            else if (_pauseRequested) SetPhase(VaultPhase.Paused, "已暂停 · 继续时由开头重新读取");
            else if (ex is BrowserResourceAccessException denied)
            {
                _sourceUnavailable = true;
                FinishVaultTransfer(denied.Message);
            }
            else
            {
                AppLog.Warn("加密下载未完成：" + ex.GetType().Name);
                // Only display application-owned failure text. Network URLs and headers stay out of the task list.
                string message = ex is InvalidDataException ? ex.Message :
                    ex is UnauthorizedAccessException ? "无法访问此资源或保存位置" :
                    ex is TimeoutException or OperationCanceledException ? "读取超时" : "读取或加密失败，请检查网络及磁盘空间";
                SetPhase(VaultPhase.Failed, message + " · 可重试");
            }
        }
        finally { _attempt = null; _pauseRequested = false; }
    }

    private void ToggleVaultTransfer()
    {
        switch (_phase)
        {
            case VaultPhase.Queued:
                SetPhase(VaultPhase.Paused, "已暂停");
                break;
            case VaultPhase.Writing:
                _pauseRequested = true;
                SetPhase(VaultPhase.Stopping, "正在暂停");
                _attempt?.Cancel();
                break;
            case VaultPhase.Paused:
            case VaultPhase.Failed:
                if (_forgotten || _sourceLifetime.IsCancellationRequested || !BrowserDownloadPath.IsCurrentWorkspace(_workspace)) break;
                SetPhase(VaultPhase.Queued, "等待加密收藏");
                BrowserDownloads.Schedule(this);
                break;
        }
    }

    private void StopVaultTransfer(string message, bool sourceExpired = false)
    {
        if (_phase is null or VaultPhase.Finished || _stopReason != null) return;
        _stopReason = message;
        _sourceUnavailable = sourceExpired;
        _pauseRequested = false;
        if (_attempt == null) FinishVaultTransfer(message);
        else
        {
            SetPhase(VaultPhase.Stopping, "正在停止");
            _attempt.Cancel();
        }
    }

    private void FinishVaultTransfer(string message)
    {
        _sourceRegistration.Unregister();
        _sourceRegistration = default;
        _sourceLifetime = default;
        _transfer = null;
        if (_staging != null) _ = _staging.ReleaseAsync();
        SetPhase(VaultPhase.Finished, message);
    }

    private void SetPhase(VaultPhase phase, string message)
    {
        bool wasPending = IsPending;
        _phase = phase;
        IsIndeterminate = phase == VaultPhase.Writing;
        Status = message;
        if (wasPending != IsPending) BrowserDownloads.RefreshPendingCount();
        OutcomeChanged?.Invoke(this);
        PropertyChanged?.Invoke(this, new(string.Empty));
    }

    internal void Forget()
    {
        _forgotten = true;
        StopVaultTransfer("会话已结束");
        if (_staging != null) _ = _staging.ReleaseAsync();
    }

    internal void ShowVaultItem()
    {
        if (_vaultId is not { } id || !BrowserDownloadPath.IsCurrentWorkspace(_workspace)) return;
        var saved = VaultService.Instance.VisibleItems.FirstOrDefault(item => item.Id == id);
        if (saved == null)
        {
            _vaultId = null;
            Status = "收藏已从媒体库移除";
            PropertyChanged?.Invoke(this, new(string.Empty));
            return;
        }
        MainWindow.Current?.ReturnToVault(new VaultViewState("", saved.IsWebCollection ? Pages.VaultPage.WebCollectionFilter : 0, id));
    }
}
