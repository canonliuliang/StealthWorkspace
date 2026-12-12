using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;
using StealthWorkspace.Services.CloudSync;
using Windows.System;

namespace StealthWorkspace.Pages;

public sealed partial class LockPage : Page
{
    private bool _busy;
    private int _failedUnlocks;
    private DispatcherTimer? _busyFeedbackDelay;
    private CancellationTokenSource? _cooldownCts;
    private CancellationTokenSource? _restoreCts;
    private CloudSyncConfig? _pendingAccount;
    private bool _afterRestore;

    public LockPage()
    {
        InitializeComponent();
        BuildLabel.Text = "关于 Stealth · " + AppInfo.DisplayVersion;
        Loaded += LockPage_Loaded;
        Unloaded += (_, _) => { _busyFeedbackDelay?.Stop(); _cooldownCts?.Cancel(); _restoreCts?.Cancel(); DiscardAccount(); };
    }

    internal void ClearSensitiveInputs()
    {
        if (_busy)
        {
            FinishBusyFeedback();
            LockAboutButton.IsEnabled = false;
        }
        _cooldownCts?.Cancel();
        _restoreCts?.Cancel();
        DiscardAccount();
        _afterRestore = false;
        UnlockPasswordBox.Password = string.Empty;
        if (CorruptPanel != null) ResumeResetPassword.Password = string.Empty;
        if (SetupPanel != null)
        {
            SetupMasterPwd.Password = SetupConfirmPwd.Password = string.Empty;
            SetupDecoyPwd.Password = SetupDecoyConfirmPwd.Password = string.Empty;
            SetDecoyPassword.IsChecked = false;
            CreationHint.Text = "";
            CreationPanel.Visibility = Visibility.Collapsed;
            WelcomePanel.Visibility = Visibility.Visible;
        }
        if (IsLoaded) CheckVaultState();
    }

    private void LockPage_Loaded(object sender, RoutedEventArgs e)
    {
        CheckVaultState();
    }

    private void CheckVaultState()
    {
        if (Frame is not { IsEnabled: true } frame || !ReferenceEquals(frame.Content, this)) return;
        var vault = VaultService.Instance;
        if (MsgInfoBar != null) MsgInfoBar.IsOpen = false;

        var spaces = VaultSpaces.List();
        ChangeSpaceButton.Visibility = spaces.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceLabel.Text = spaces.Count > 1 ? spaces.FirstOrDefault(space => space.IsCurrent)?.Title ?? "私人工作区" : "私人工作区";
        bool corrupted = vault.IsCorrupted;
        bool unlock = !corrupted && vault.HasVault;
        if (corrupted)
        {
            if (CorruptPanel == null) FindName(nameof(CorruptPanel));
            CorruptDetailText.Text = string.IsNullOrEmpty(vault.LoadError)
                ? "加密配置无法解密或已损坏。为避免覆盖数据，应用不会自动进入首次设置。"
                : vault.LoadError;
        }

        if (CorruptPanel != null) ResumeResetPanel.Visibility = corrupted && vault.CanResumeReset ? Visibility.Visible : Visibility.Collapsed;
        bool setup = !corrupted && !unlock;
        if (setup && SetupPanel == null) FindName(nameof(SetupPanel));
        var form = (unlock ? UnlockPanel : setup ? SetupPanel : CorruptPanel)
            ?? throw new InvalidOperationException("锁屏表单未能加载。");
        bool firstPresentation = LockCard.Visibility != Visibility.Visible;
        bool switchedForm = form.Visibility != Visibility.Visible;
        UnlockPanel.Visibility = unlock ? Visibility.Visible : Visibility.Collapsed;
        if (SetupPanel != null) SetupPanel.Visibility = setup ? Visibility.Visible : Visibility.Collapsed;
        if (CorruptPanel != null) CorruptPanel.Visibility = corrupted ? Visibility.Visible : Visibility.Collapsed;
        OpeningStatus.Visibility = Visibility.Collapsed;
        LockCard.Visibility = Visibility.Visible;
        // Animate the completed layout once. Focus and password input are ready immediately.
        if (firstPresentation) UiMotion.Reveal(LockCard, MotionCue.Inline);
        else if (switchedForm) UiMotion.Reveal(form, MotionCue.Fade);
        if (unlock && vault.UnlockRetryAfterSeconds is > 0 and var seconds)
        {
            _ = CoolDownAsync(seconds);
            FocusField(LockAboutButton, reportLockReady: true);
        }
        else FocusField(corrupted ? RetryButton : unlock ? UnlockPasswordBox : CreationPanel.Visibility == Visibility.Visible ? SetupMasterPwd : LocalSetupButton, reportLockReady: true);
    }

    private void FocusField(Control target, bool reportLockReady = false)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsLoaded || Frame is not { IsEnabled: true } frame || !ReferenceEquals(frame.Content, this) || !target.IsEnabled) return;
            target.Focus(FocusState.Programmatic);
            if (!reportLockReady || !SmokeTest.CheckingPackageStartup) return;
            if (target.IsLoaded && target.Visibility == Visibility.Visible && target.ActualWidth > 0 && target.ActualHeight > 0) SmokeTest.RecordPackageLockPageLoaded();
            else
            {
                target.SizeChanged -= ReportLockFieldReady;
                target.SizeChanged += ReportLockFieldReady;
            }
        });
    }

    private void ReportLockFieldReady(object sender, SizeChangedEventArgs args)
    {
        var target = (Control)sender;
        if (!IsLoaded || Frame is not { IsEnabled: true } frame || !ReferenceEquals(frame.Content, this) || !target.IsEnabled ||
            target.XamlRoot == null || !target.IsLoaded || target.Visibility != Visibility.Visible || args.NewSize.Width <= 0 || args.NewSize.Height <= 0) return;
        target.SizeChanged -= ReportLockFieldReady;
        SmokeTest.RecordPackageLockPageLoaded();
    }

    private void UnlockBtn_Click(object sender, RoutedEventArgs e)
    {
        _ = DoUnlockAsync();
    }

    private void UnlockPasswordBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            _ = DoUnlockAsync();
            e.Handled = true;
        }
    }

    private static void PrepareChromeWhile(Task passwordWork)
    {
        if (passwordWork.IsCompleted) return;
        try { MainWindow.Current?.PrepareWorkspaceChrome(); }
        catch (Exception ex) { AppLog.Warn("工作区导航预载失败: " + ex.GetType().Name); }
    }

    private async Task DoUnlockAsync()
    {
        if (_busy || _cooldownCts != null) return;

        string password = UnlockPasswordBox.Password;
        if (string.IsNullOrEmpty(password))
        {
            ShowMessage("请输入密码", InfoBarSeverity.Warning, UnlockPasswordBox);
            return;
        }

        UnlockPasswordBox.Password = string.Empty;
        SetBusy(true, "正在校验密码…");
        try
        {
            // PBKDF2 (600k iterations) must never run on the UI thread.
            var verifying = VaultService.Instance.VerifyPasswordAsync(password);
            PrepareChromeWhile(verifying);
            using var result = await verifying;

            switch (result.Status)
            {
                case VaultUnlockStatus.Success:
                    UnlockPasswordBox.Password = string.Empty;
                    bool opened = await Task.Run(() =>
                    {
                        var vault = VaultService.Instance;
                        if (!vault.ApplyUnlock(result, deferMediaUpgrade: true)) return false;
                        // Only the personal library needs background I/O. A temporary
                        // workspace is created on the UI thread after the final lock check.
                        if (!result.IsDecoy) SettingsService.Instance.SetBookmarkWorkspace(false);
                        vault.StartMediaUpgrade();
                        return vault.IsUnlocked;
                    });
                    if (opened && VaultService.Instance.IsUnlocked)
                    {
                        MainWindow.Current?.OnUnlocked(_afterRestore && !result.IsDecoy);
                    }
                    else
                    {
                        ShowMessage("无法加载保险箱，请重试。", InfoBarSeverity.Error);
                    }
                    break;

                case VaultUnlockStatus.LockedOut:
                    ShowMessage(result.Message, InfoBarSeverity.Warning);
                    UnlockPasswordBox.Password = string.Empty;
                    _ = CoolDownAsync(result.RetryAfterSeconds);
                    break;

                case VaultUnlockStatus.Corrupted:
                    UnlockPasswordBox.Password = string.Empty;
                    CheckVaultState();
                    break;

                case VaultUnlockStatus.NoVault:
                    UnlockPasswordBox.Password = string.Empty;
                    CheckVaultState();
                    break;

                case VaultUnlockStatus.Error:
                    UnlockPasswordBox.Password = string.Empty;
                    ShowMessage(string.IsNullOrEmpty(result.Message) ? "校验失败。" : result.Message, InfoBarSeverity.Error);
                    break;

                default:
                    UnlockPasswordBox.Password = string.Empty;
                    ShowMessage("密码错误，请重试", InfoBarSeverity.Error, UnlockPasswordBox);
                    break;
            }
        }
        catch (Exception ex)
        {
            UnlockPasswordBox.Password = string.Empty;
            AppLog.Error("解锁流程异常", ex);
            ShowMessage("解锁时发生内部错误，请重试。", InfoBarSeverity.Error);
        }
        finally
        {
            if (!VaultService.Instance.IsUnlocked)
                AutomationProperties.SetItemStatus(UnlockButton, "failed." + ++_failedUnlocks);
            SetBusy(false, string.Empty);
        }
    }

    private async Task CoolDownAsync(int seconds)
    {
        if (seconds <= 0) return;

        _cooldownCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _cooldownCts = cts;

        FinishBusyFeedback();
        UnlockButton.IsEnabled = false;
        UnlockPasswordBox.IsEnabled = false;
        try
        {
            ShowMessage("尝试次数过多，请稍后再试。", InfoBarSeverity.Warning);
            CooldownText.Visibility = Visibility.Visible;
            long deadline = Environment.TickCount64 + seconds * 1000L;
            while ((int)Math.Ceiling((deadline - Environment.TickCount64) / 1000d) is > 0 and var remaining)
            {
                if (!IsLoaded || cts.IsCancellationRequested) return;
                CooldownText.Text = $"{remaining} 秒后可重试";
                await Task.Delay(1000, cts.Token);
            }
            MsgInfoBar.IsOpen = false;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(_cooldownCts, cts))
            {
                CooldownText.Visibility = Visibility.Collapsed;
                _cooldownCts = null;
                UnlockButton.IsEnabled = !_busy;
                UnlockPasswordBox.IsEnabled = !_busy;
            }
        }
        FocusField(UnlockPasswordBox);
    }

    private async void SetupConfirmBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        string master = SetupMasterPwd.Password;
        string confirm = SetupConfirmPwd.Password;
        string decoy = SetDecoyPassword.IsChecked == true ? SetupDecoyPwd.Password : string.Empty;
        string decoyConfirm = SetDecoyPassword.IsChecked == true ? SetupDecoyConfirmPwd.Password : string.Empty;

        if (string.IsNullOrWhiteSpace(master))
        {
            ShowMessage("访问密码不能为空", InfoBarSeverity.Warning, SetupMasterPwd);
            return;
        }
        if (!VaultService.HasNewPasswordLength(master))
        {
            ShowMessage($"访问密码至少需要 {VaultService.MinPasswordLength} 个字符", InfoBarSeverity.Warning, SetupMasterPwd);
            return;
        }
        if (!string.Equals(master, confirm, StringComparison.Ordinal))
        {
            ShowMessage("两次输入的密码不一致", InfoBarSeverity.Warning, SetupConfirmPwd);
            return;
        }

        if (SetDecoyPassword.IsChecked == true)
        {
            if (!VaultService.HasNewPasswordLength(decoy))
            {
                ShowMessage($"诱饵密码至少需要 {VaultService.MinPasswordLength} 个字符", InfoBarSeverity.Warning, SetupDecoyPwd);
                return;
            }
            if (!string.Equals(decoy, decoyConfirm, StringComparison.Ordinal))
            {
                ShowMessage("两次输入的诱饵密码不一致", InfoBarSeverity.Warning, SetupDecoyConfirmPwd);
                return;
            }
            if (string.Equals(decoy, master, StringComparison.Ordinal))
            {
                ShowMessage("诱饵密码不能与主密码相同", InfoBarSeverity.Warning, SetupDecoyPwd);
                return;
            }
        }

        SetBusy(true, "正在创建加密保险箱…");
        try
        {
            var creating = VaultService.Instance.InitializeVaultAsync(master, string.IsNullOrEmpty(decoy) ? null : decoy);
            PrepareChromeWhile(creating);
            await creating;

            SetupMasterPwd.Password = string.Empty;
            SetupConfirmPwd.Password = string.Empty;
            SetupDecoyPwd.Password = string.Empty;
            SetupDecoyConfirmPwd.Password = string.Empty;
            var account = _pendingAccount;
            _pendingAccount = null;
            if (account != null && VaultService.Instance.IsUnlocked)
            {
                try { await CloudSyncService.Instance.AttachAccountAsync(account,CancellationToken.None); }
                catch (Exception ex)
                {
                    _ = CloudSyncService.AbandonLoginAsync(account);
                    AppLog.Warn("创建保险箱后未能保存账号：" + ex.GetType().Name);
                    VaultService.Instance.Lock();
                    CheckVaultState();
                    ShowMessage("本机保险箱已创建。解锁后请在账号页重新登录。", InfoBarSeverity.Warning);
                    return;
                }
            }
            else if (account != null) _ = CloudSyncService.AbandonLoginAsync(account);
            if (VaultService.Instance.IsUnlocked) MainWindow.Current?.OnUnlocked(account != null);
            else
            {
                CheckVaultState();
                ShowMessage("保险箱已创建，请重新输入密码解锁。", InfoBarSeverity.Informational);
            }
        }
        catch (Exception ex)
        {
            ClearSensitiveInputs();
            AppLog.Error("初始化保险箱失败", ex);
            ShowMessage("创建保险箱失败：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            SetBusy(false, string.Empty);
        }
    }

    private void RetryBtn_Click(object sender, RoutedEventArgs e)
    {
        VaultService.Instance.ReloadConfig();
        CheckVaultState();
    }

    private async void ResumeReset_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !VaultService.Instance.CanResumeReset) return;
        string password = ResumeResetPassword.Password;
        ResumeResetPassword.Password = string.Empty;
        if (password.Length == 0)
        {
            ShowMessage("请输入原主密码。", InfoBarSeverity.Warning, ResumeResetPassword);
            return;
        }
        SetBusy(true, "正在验证并继续上次重置…");
        try
        {
            await VaultService.Instance.ResumeResetAsync(password);
            CheckVaultState();
            ShowMessage("已完成上次重置。", InfoBarSeverity.Success);
        }
        catch (Exception ex) { ShowMessage(ex.Message, InfoBarSeverity.Error); }
        finally { SetBusy(false, string.Empty); }
    }

    private void SetBusy(bool busy, string text)
    {
        _busy = busy;
        if (busy)
        {
            if (BusyPanel == null) FindName(nameof(BusyPanel));
            if (MsgInfoBar != null) MsgInfoBar.IsOpen = false;
            BusyText.Text = text;
            LockAboutButton.IsEnabled = false;
            if (_busyFeedbackDelay == null)
            {
                _busyFeedbackDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
                _busyFeedbackDelay.Tick += ShowBusyFeedback;
            }
            _busyFeedbackDelay.Start();
        }
        else FinishBusyFeedback();
        ChangeSpaceButton.IsEnabled = !busy;
        UnlockButton.IsEnabled = !busy && _cooldownCts == null;
        if (SetupPanel != null)
        {
            SetupButton.IsEnabled = SetupMasterPwd.IsEnabled = SetupConfirmPwd.IsEnabled = !busy;
            SetDecoyPassword.IsEnabled = SetupDecoyPwd.IsEnabled = SetupDecoyConfirmPwd.IsEnabled = !busy;
            BackToWelcome.IsEnabled = LocalSetupButton.IsEnabled = RestoreCloudButton.IsEnabled = RestoreBackupButton.IsEnabled = !busy;
        }
        UnlockPasswordBox.IsEnabled = !busy && _cooldownCts == null;
    }

    private void ShowBusyFeedback(object? sender, object args)
    {
        _busyFeedbackDelay?.Stop();
        if (!_busy || !IsLoaded || _cooldownCts != null || BusyPanel == null) return;
        LockAboutButton.Visibility = Visibility.Collapsed;
        BusyRing.IsActive = true;
        UiMotion.SetVisible(BusyPanel, true, MotionCue.Fade);
    }

    private void FinishBusyFeedback()
    {
        _busyFeedbackDelay?.Stop();
        if (BusyPanel != null)
        {
            BusyRing.IsActive = false;
            UiMotion.SetVisible(BusyPanel, false, MotionCue.Fade);
        }
        LockAboutButton.IsEnabled = true;
        if (IsLoaded) UiMotion.SetVisible(LockAboutButton, true, MotionCue.Fade);
        else LockAboutButton.Visibility = Visibility.Visible;
    }

    private async void OpenAbout_Click(object sender, RoutedEventArgs args) => await AboutDialog.OpenAsync(this);

    private void DecoySetupChanged(object sender, RoutedEventArgs args)
    {
        if (DecoySetupFields == null) return;
        bool enabled = SetDecoyPassword.IsChecked == true;
        UiMotion.SetVisible(DecoySetupFields, enabled);
        if (!enabled) SetupDecoyPwd.Password = SetupDecoyConfirmPwd.Password = string.Empty;
    }

    internal async Task CheckSetupControlsAsync(bool createDecoy, Func<LockPage?> currentLock)
    {
        var vault = VaultService.Instance;
        if (!SmokeTest.UiSmoke || !AppPaths.HasDataRootOverride || vault.HasVault)
            throw new InvalidOperationException("Setup controls require an empty isolated test vault");
        if (!IsLoaded || SetupPanel?.Visibility != Visibility.Visible) throw new InvalidOperationException("First-run form is missing");
        if (WelcomePanel.Visibility != Visibility.Visible || CreationPanel.Visibility != Visibility.Collapsed ||
            !LocalSetupButton.IsEnabled || !RestoreCloudButton.IsEnabled) throw new InvalidOperationException("First-run choices are missing");
        MediaAcceptance.Invoke(LocalSetupButton);
        for (int i = 0; i < 80 && CreationPanel.Visibility != Visibility.Visible; i++) await Task.Delay(20);
        if (CreationPanel.Visibility != Visibility.Visible) throw new InvalidOperationException("Local setup unavailable");
        const string master = "Fixture-SmokeTest#123", decoy = "Secondary#Fixture17";
        SetupMasterPwd.Password = SetupConfirmPwd.Password = master;
        SetDecoyPassword.IsChecked = true;
        MediaAcceptance.Invoke(SetupButton);
        for (int i = 0; i < 80 && MsgInfoBar?.IsOpen != true; i++) await Task.Delay(20);
        if (vault.HasVault || MsgInfoBar?.IsOpen != true || MsgInfoBar.Severity != InfoBarSeverity.Warning)
            throw new InvalidOperationException("An enabled blank secondary password must require a correction");
        SetupDecoyPwd.Password = SetupDecoyConfirmPwd.Password = decoy;
        SetDecoyPassword.IsChecked = false;
        if (SetupDecoyPwd.Password.Length != 0 || SetupDecoyConfirmPwd.Password.Length != 0 || DecoySetupFields.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Clearing the optional password left input behind");
        if (createDecoy)
        {
            SetDecoyPassword.IsChecked = true;
            SetupDecoyPwd.Password = SetupDecoyConfirmPwd.Password = decoy;
        }
        MediaAcceptance.Invoke(SetupButton);
        for (int i = 0; i < 300 && !vault.IsUnlocked; i++) await Task.Delay(20);
        if (!vault.IsUnlocked || vault.IsDecoyMode) throw new InvalidOperationException("Setup failed to open the primary vault");
        async Task<LockPage> OpenLockAsync()
        {
            MainWindow.Current!.LockWorkspace();
            for (int i = 0; i < 200 && currentLock() is not { IsLoaded: true }; i++) await Task.Delay(20);
            var lockPage = currentLock() ?? throw new InvalidOperationException("Lock page did not open");
            if (!lockPage.IsLoaded || lockPage.SetupPanel != null || lockPage.UnlockPanel.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Everyday lock instantiated first-run controls");
            return lockPage;
        }
        async Task SubmitAsync(LockPage page, string password)
        {
            page.UnlockPasswordBox.Password = password;
            MediaAcceptance.Invoke(page.UnlockButton);
            for (int i = 0; i < 300 && (page._busy || page.UnlockPasswordBox.Password.Length > 0); i++) await Task.Delay(20);
            if (page._busy || page.UnlockPasswordBox.Password.Length > 0) throw new InvalidOperationException("Unlock button did not finish");
        }
        var ordinary = await OpenLockAsync();
        await SubmitAsync(ordinary, master);
        if (!vault.IsUnlocked || vault.IsDecoyMode) throw new InvalidOperationException("Primary password did not open the primary vault");
        ordinary = await OpenLockAsync();
        await SubmitAsync(ordinary, decoy);
        if (createDecoy ? !vault.IsUnlocked || !vault.IsDecoyMode : vault.IsUnlocked)
            throw new InvalidOperationException("Secondary password did not match the selected setup mode");
        if (!createDecoy && (!ordinary.MsgInfoBar.IsOpen || ordinary.MsgInfoBar.Severity != InfoBarSeverity.Error))
            throw new InvalidOperationException("Unlock did not report the disabled second password as incorrect");
        SmokeTest.Report($"setup controls: cleared disabled secrets, primary opened, secondary enabled={createDecoy}; everyday lock left setup uncreated");
    }

    private async void RestoreBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        using var restore = _restoreCts = new CancellationTokenSource();
        SetBusy(true, "正在选择备份…");
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(MainWindow.CurrentHandle));
            picker.FileTypeFilter.Add(".swbackup");
            picker.FileTypeFilter.Add(TransferEnvelope.Extension);
            var source = await WorkspaceNativeDialogs.PickAsync(picker.PickSingleFileAsync, allowOnLockPage: true);
            if (source == null || !IsLoaded) return;
            bool transfer = TransferEnvelope.IsPackage(source.Path);
            string? password = transfer ? await TransferPasswordDialog.AskAsync(XamlRoot, create: false, allowOnLockPage: true) : null;
            if (transfer && password == null) return;
            BusyText.Text = "正在校验并恢复备份…";
            int count = transfer ? await VaultService.Instance.RestoreTransferPackageAsync(source.Path, password!, restore.Token)
                : await VaultService.Instance.RestoreBackupAsync(source.Path, restore.Token);
            CheckVaultState();
            ShowMessage($"已恢复 {count} 个文件，请使用原保险箱密码解锁。", InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) when (restore.IsCancellationRequested) { }
        catch (Exception ex) { ShowMessage("恢复失败：" + ex.Message, InfoBarSeverity.Error); }
        finally { _restoreCts = null; SetBusy(false, string.Empty); }
    }

    private void DiscardAccount()
    {
        var account = _pendingAccount;
        _pendingAccount = null;
        if (account != null) _ = CloudSyncService.AbandonLoginAsync(account);
    }

    private void LocalSetup_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy) StartCreation();
    }

    private void StartCreation()
    {
        if (MsgInfoBar != null) MsgInfoBar.IsOpen = false;
        CreationHint.Text = _pendingAccount == null
            ? "主密码用来解锁本机资料。请妥善保管，忘记后无法找回。"
            : "邮箱已验证。请单独设置保险箱主密码，创建后再选择同步内容。";
        WelcomePanel.Visibility = Visibility.Collapsed;
        CreationPanel.Visibility = Visibility.Visible;
        UiMotion.Reveal(CreationPanel, MotionCue.Fade);
        FocusField(SetupMasterPwd);
    }

    private void BackToWelcome_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        ClearSensitiveInputs();
        UiMotion.Reveal(WelcomePanel, MotionCue.Fade);
    }

    private async void ChangeSpace_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || XamlRoot == null) return;
        try { await VaultPicker.ShowAsync(XamlRoot, locked:true); }
        catch (Exception ex) { ShowMessage(CloudSyncService.UserMessage(ex),InfoBarSeverity.Error); }
    }

    private async void RestoreCloud_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || XamlRoot == null || VaultService.Instance.HasVault) return;
        using var restore = _restoreCts = new CancellationTokenSource();
        CloudSyncConfig? account = null;
        try
        {
            var input = await AccountSignIn.ShowAsync(XamlRoot, setup:true);
            account = input?.Account;
            if (input == null || !IsLoaded || restore.IsCancellationRequested) return;
            if (account is { VaultBound:false })
            {
                _pendingAccount = account;
                account = null;
                StartCreation();
                return;
            }

            string? password = await AccountSignIn.AskPasswordAsync(XamlRoot, setup:true);
            if (string.IsNullOrEmpty(password) || !IsLoaded || restore.IsCancellationRequested) return;
            SetBusy(true, "正在验证云端保险箱…");
            var progress = new Progress<CloudSyncProgress>(p =>
            {
                if (IsLoaded && ReferenceEquals(_restoreCts,restore)) BusyText.Text = p.Message;
            });
            var service = CloudSyncService.Instance;
            var result = account == null
                ? await service.LoginAndRestoreNewDeviceAsync(input.Email, password, input.Server, progress, restore.Token)
                : await service.RestoreAccountAsync(account, password, progress, restore.Token);
            _afterRestore = true;
            account = null;
            if (!IsLoaded || restore.IsCancellationRequested) return;
            CheckVaultState();
            ShowMessage(result.Summary + " 请用原主密码解锁。", InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) when (restore.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsLoaded && !restore.IsCancellationRequested)
            {
                CheckVaultState();
                ShowMessage(CloudSyncService.UserMessage(ex), InfoBarSeverity.Error);
            }
        }
        finally
        {
            if (account != null) _ = CloudSyncService.AbandonLoginAsync(account);
            _restoreCts = null;
            if (_busy) SetBusy(false, string.Empty);
        }
    }

    internal void ReportSystemLockUnavailable() =>
        ShowMessage("暂时无法接收 Windows 会话锁定通知。请稍后重新解锁。", InfoBarSeverity.Warning);

    private void ShowMessage(string message, InfoBarSeverity severity, Control? focusTarget = null)
    {
        var messageBar = MsgInfoBar ?? (InfoBar)FindName(nameof(MsgInfoBar));
        messageBar.Message = message;
        messageBar.Severity = severity;
        if (!messageBar.IsOpen)
        {
            messageBar.IsOpen = true;
            UiMotion.Reveal(messageBar, MotionCue.Fade);
        }
        if (focusTarget != null) FocusField(focusTarget);
    }
}
