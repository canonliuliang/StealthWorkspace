using System.Security;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Services;
using Windows.ApplicationModel.DataTransfer;

namespace StealthWorkspace.Controls;

public sealed partial class AboutDialog : ContentDialog
{
    private sealed record LicenseDocument(string Name, string? File);

    private readonly XamlRoot _host;
    private readonly List<LicenseDocument> _documents = [];
    private bool _legalLoaded;
    private CancellationTokenSource? _licenseRead;
    private CancellationTokenSource? _updateCts;
    internal Func<DataPackage, ClipboardContentOptions, bool> WriteDiagnostics { private get; set; } = Clipboard.SetContentWithOptions;

    private void Dismiss_Click(object sender, RoutedEventArgs e) => Hide();

    private AboutDialog(XamlRoot root)
    {
        InitializeComponent();
        _host = XamlRoot = root;
        ProductText.Text = AboutInfo.ProductName;
        VersionText.Text = AppInfo.DisplayVersion;
        BuildTimeText.Text = "构建于 " + AboutInfo.LocalTime(AppInfo.BuildTimeUtc);
        PublicationStatus.Text = AboutInfo.Status;
        LatestPublicText.Text = "最新公开版本  " + AboutInfo.LatestPublic;
        if (AppInfo.IsPublic && AppInfo.PublishedAtUtc is { } date)
        {
            PublishedDateText.Text = "发布日期  " + AboutInfo.LocalTime(date);
            PublishedDateText.Visibility = Visibility.Visible;
        }
        BuildDetails.Text = string.Join(Environment.NewLine, new[]
        {
            $"构建编号  {AppInfo.BuildId}", $"Git 提交  {AppInfo.Commit ?? "无法获取"}", $"源码状态  {AboutInfo.SourceState}",
            $"Windows 文件版本  {AppInfo.NumericVersion}", $"构建配置  {AppInfo.BuildConfiguration} · {AppInfo.RuntimeIdentifier}"
        });
        foreach (string note in AboutInfo.Changes) ChangeList.Children.Add(new TextBlock { Text = "•  " + note, TextWrapping = TextWrapping.Wrap });
        if (ChangeList.Children.Count == 0) ChangeList.Children.Add(new TextBlock { Text = "此构建未附本版更新记录。", TextWrapping = TextWrapping.Wrap });
        WebsiteLink.NavigateUri = new(AboutInfo.Website);
        RepositoryLink.NavigateUri = new(AboutInfo.Repository);
        IssuesLink.NavigateUri = new(AboutInfo.Issues);
        UpdateSize();
        RefreshAboutUpdateUi();
        AppUpdateService.Instance.StateChanged += OnUpdateStateChanged;
        Opened += (_, _) => _host.Changed += HostSizeChanged;
        Closed += (_, _) =>
        {
            _host.Changed -= HostSizeChanged;
            AppUpdateService.Instance.StateChanged -= OnUpdateStateChanged;
            _licenseRead?.Cancel();
            _updateCts?.Cancel();
            _updateCts?.Dispose();
            _updateCts = null;
        };
    }

    internal static async Task OpenAsync(FrameworkElement owner)
    {
        if (!owner.IsLoaded || owner.XamlRoot is not { } root) return;
        try { await WorkspaceDialogs.ShowAsync(new AboutDialog(root), () => owner.IsLoaded && owner.XamlRoot == root, allowOnLockPage: owner is Pages.LockPage); }
        catch (Exception ex) { AppLog.Warn("无法显示本机版本信息：" + ex.GetType().Name); }
    }

    private void HostSizeChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateSize();
    private void UpdateSize()
    {
        AboutFrame.Width = Math.Clamp(_host.Size.Width - 108, 160, 450);
        AboutFrame.MaxHeight = Math.Clamp(_host.Size.Height - 136, 110, 570);
    }

    private void CopyDiagnostics_Click(object sender, RoutedEventArgs args)
    {
        bool copied = BrowserShareLink.TryWritePrivateClipboard(AboutInfo.Diagnostics(), WriteDiagnostics);
        CopyFeedback.Text = copied ? "已复制版本、构建和运行环境信息。" : "剪贴板暂不可用，请重试。";
        CopyFeedback.Visibility = Visibility.Visible;
    }

    private void OnUpdateStateChanged()
    {
        if (DispatcherQueue.HasThreadAccess) RefreshAboutUpdateUi();
        else DispatcherQueue.TryEnqueue(RefreshAboutUpdateUi);
    }

    private void RefreshAboutUpdateUi()
    {
        var svc = AppUpdateService.Instance;
        var state = svc.State;
        var info = svc.AvailableUpdate;
        bool hasNewer = info != null && AppUpdateVersion.IsNewer(info.Version, AppInfo.ProductVersion);

        CheckUpdateButton.IsEnabled = !svc.IsBusy;
        CheckUpdateButton.Visibility = state == AppUpdateState.ReadyToRestart ? Visibility.Collapsed : Visibility.Visible;

        if (state == AppUpdateState.ReadyToRestart && svc.StagedUpdate != null)
        {
            ApplyUpdateButton.Content = "立即重启更新";
            ApplyUpdateButton.Visibility = Visibility.Visible;
            ApplyUpdateButton.IsEnabled = true;
        }
        else if (state is AppUpdateState.UpdateAvailable or AppUpdateState.Error && hasNewer)
        {
            ApplyUpdateButton.Content = info!.CanAutoApply ? "下载并更新" : "前往发布页";
            ApplyUpdateButton.Visibility = Visibility.Visible;
            ApplyUpdateButton.IsEnabled = !svc.IsBusy;
        }
        else
        {
            ApplyUpdateButton.Visibility = Visibility.Collapsed;
        }

        if (state == AppUpdateState.Downloading)
        {
            AboutUpdateProgress.Visibility = Visibility.Visible;
            if (svc.LastProgress is { Fraction: > 0 } p)
            {
                AboutUpdateProgress.IsIndeterminate = false;
                AboutUpdateProgress.Value = Math.Clamp(p.Fraction * 100.0, 2, 100);
            }
            else AboutUpdateProgress.IsIndeterminate = true;
        }
        else if (state == AppUpdateState.Checking)
        {
            AboutUpdateProgress.Visibility = Visibility.Visible;
            AboutUpdateProgress.IsIndeterminate = true;
        }
        else
        {
            AboutUpdateProgress.IsIndeterminate = false;
            AboutUpdateProgress.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(svc.StatusMessage))
        {
            AboutUpdateStatus.Text = svc.StatusMessage;
            AboutUpdateStatus.Visibility = Visibility.Visible;
        }
        else
        {
            AboutUpdateStatus.Visibility = Visibility.Collapsed;
        }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs args)
    {
        var svc = AppUpdateService.Instance;
        if (svc.IsBusy) return;
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var progress = new Progress<AppUpdateProgress>(_ => RefreshAboutUpdateUi());
        try
        {
            var result = await svc.OneClickUpdateAsync(progress, _updateCts.Token);
            if (result.Status == OneClickUpdateStatus.ReadyToApply)
            {
                RefreshAboutUpdateUi();
                await Task.Delay(900, _updateCts.Token);
                if (svc.LaunchApplyUpdateAndRequestExit())
                {
                    Hide();
                    MainWindow.Current?.RequestCloseForUpdate();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AboutUpdateStatus.Text = "自动更新失败：" + ex.Message;
            AboutUpdateStatus.Visibility = Visibility.Visible;
        }
        finally { RefreshAboutUpdateUi(); }
    }

    private async void ApplyUpdate_Click(object sender, RoutedEventArgs args)
    {
        var svc = AppUpdateService.Instance;
        if (svc.State == AppUpdateState.ReadyToRestart && svc.StagedUpdate != null)
        {
            try
            {
                if (svc.LaunchApplyUpdateAndRequestExit())
                {
                    Hide();
                    MainWindow.Current?.RequestCloseForUpdate();
                }
            }
            catch (Exception ex)
            {
                AboutUpdateStatus.Text = "启动更新失败：" + ex.Message;
                AboutUpdateStatus.Visibility = Visibility.Visible;
            }
            return;
        }

        var info = svc.AvailableUpdate;
        if (info == null || svc.IsBusy) return;
        if (!info.CanAutoApply)
        {
            try
            {
                var uri = AppUpdateService.ValidateUpdateUrl(info.ReleaseUrl, allowLoopbackHttp: false);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch { }
            return;
        }

        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var progress = new Progress<AppUpdateProgress>(_ => RefreshAboutUpdateUi());
        try
        {
            await svc.DownloadAndStageUpdateAsync(info, progress, _updateCts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AboutUpdateStatus.Text = "下载更新失败：" + ex.Message;
            AboutUpdateStatus.Visibility = Visibility.Visible;
        }
        finally { RefreshAboutUpdateUi(); }
    }

    private void Legal_Expanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        if (_legalLoaded) return;
        _legalLoaded = true;
        foreach (var component in AboutInfo.Components())
        {
            if (component.Links.Count == 0)
            {
                DependencyLinks.Children.Add(new TextBlock
                {
                    Text = component.Name + " · " + component.Terms, TextWrapping = TextWrapping.Wrap, Margin = new(4, 3, 4, 3)
                });
                continue;
            }
            foreach (var link in component.Links)
            {
                var name = component.Name;
                if (link.AbsolutePath.Contains("third-party", StringComparison.OrdinalIgnoreCase)) name += " · 第三方声明";
                else if (component.Links.Count > 1) name += " · " + (link.AbsolutePath.Contains("microsoft-ui-xaml") ? "WinUI" :
                    link.AbsolutePath.Contains("WindowsAppSDK") ? "Windows App SDK" : "许可证");
                DependencyLinks.Children.Add(new HyperlinkButton
                {
                    NavigateUri = link, Content = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap }, Padding = new(4, 2, 4, 2)
                });
            }
        }
        // Installer-owned license files are the only local documents this lock-screen view can open.
        try
        {
            foreach (var (fileName, label) in new[] { ("LICENSE", "Stealth · GPL-3.0-only"), ("WINDOWS-LINKING-EXCEPTION.txt", "Windows 组件链接许可") })
            {
                var file = new FileInfo(Path.Combine(AppContext.BaseDirectory, fileName));
                if (file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.Length is > 0 and <= 4 * 1024 * 1024)
                    _documents.Add(new(label, file.FullName));
            }
            if (AboutInfo.EmbeddedLicense().Length > 0) _documents.Add(new("AngleSharp · MIT", null));
            var root = new DirectoryInfo(Path.Combine(AppContext.BaseDirectory, "licenses"));
            if (root.Exists && !root.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
                foreach (var package in root.EnumerateDirectories("*", options).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
                    foreach (var file in package.EnumerateFiles("*", options).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        if (!IsLicenseFile(file)) continue;
                        _documents.Add(new(package.Name + " · " + file.Name, file.FullName));
                    }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
        foreach (var doc in _documents) LicensePicker.Items.Add(doc.Name);
        LicensePicker.IsEnabled = _documents.Count > 0;
    }

    private static bool IsLicenseFile(FileInfo file)
    {
        string stem = Path.GetFileNameWithoutExtension(file.Name);
        return (file.Extension.Length == 0 || file.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".md", StringComparison.OrdinalIgnoreCase)) &&
            (stem.Equals("license", StringComparison.OrdinalIgnoreCase) || stem.Equals("notice", StringComparison.OrdinalIgnoreCase) ||
             stem.Equals("sdk_license", StringComparison.OrdinalIgnoreCase) ||
             stem.Equals("third-party-notices", StringComparison.OrdinalIgnoreCase)) && file.Length is > 0 and <= 4 * 1024 * 1024;
    }

    private async void License_Changed(object sender, SelectionChangedEventArgs args)
    {
        _licenseRead?.Cancel();
        int index = LicensePicker.SelectedIndex;
        if (index < 0 || index >= _documents.Count) return;
        var doc = _documents[index];
        using var request = new CancellationTokenSource();
        _licenseRead = request;
        LicenseText.Visibility = Visibility.Visible;
        LicenseText.Text = "正在读取…";
        try
        {
            string content = doc.File == null ? AboutInfo.EmbeddedLicense() : await File.ReadAllTextAsync(doc.File, request.Token);
            if (!request.IsCancellationRequested) LicenseText.Text = content;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            if (!request.IsCancellationRequested) LicenseText.Text = "此许可文档暂时无法读取。";
        }
        finally { if (ReferenceEquals(_licenseRead, request)) _licenseRead = null; }
    }
}
