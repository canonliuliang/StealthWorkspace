using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;
using StealthWorkspace.Services.CloudSync;

namespace StealthWorkspace.Pages;

public sealed partial class AccountPage : Page
{
    private static CloudSyncService Service => CloudSyncService.Instance;
    private static VaultService Vault => VaultService.Instance;
    private long _epoch;
    private CancellationTokenSource? _life;
    private CancellationTokenSource? _operation;
    private CancellationTokenSource? _reading;
    private CloudAccountDisplay _account = new(false,"","","",false);
    private CloudSyncState _state = new();
    private CloudSyncOverview? _overview;
    private SyncEstimate? _estimate;
    private bool _readingSize;
    private bool _different;
    private bool _editing;
    private bool _updating;
    private bool _signed;
    private bool _offline;
    private int _selected;
    private int _refreshQueued;
    private bool Alive => _life is { IsCancellationRequested:false } && IsLoaded
        && ReferenceEquals(Frame?.Content,this) && Vault.IsCloudSyncSessionValid(_epoch);
    private bool Busy => _operation != null;
    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public AccountPage()
    {
        InitializeComponent();
        foreach (var row in new[] { StorageRow, DeviceCountRow, LocalBackup, LocalSwitch, MediaRow, AutoRow, ServiceRow, SignOutRow })
            row.ShowDivider(true);
        Loaded += Opened;
        Unloaded += Closed;
    }

    private void Opened(object sender, RoutedEventArgs e)
    {
        _epoch = Vault.CollectionEpoch;
        if (_life != null || !Vault.IsCloudSyncSessionValid(_epoch)) return;
        _life = new();
        Service.StateChanged += Changed;
        Reload(reset:true);
        if (_signed) _ = ReadOverviewAsync();
    }

    private void Closed(object sender, RoutedEventArgs e)
    {
        Service.StateChanged -= Changed;
        _life?.Cancel();
        _life?.Dispose();
        _life = null;
        _overview = null;
        _account = new(false,"","","",false);
        _state = new();
        IdentityPhoto.Initials = IdentityTitle.Text = IdentitySubtitle.Text = MailboxRow.Description = "";
        ScopeSpaceText.Text = StorageRow.Description = "";
        AdminConsole.Visibility = Visibility.Collapsed;
        ScopeUsage.Value = 0;
        DeviceList.Children.Clear();
        ActivityList.Children.Clear();
        RecordList.Children.Clear();
        AccountNotice.IsOpen = false;
    }

    private void Changed()
    {
        if (Interlocked.Exchange(ref _refreshQueued,1) != 0) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _refreshQueued,0);
            if (Alive && !Busy) Reload();
        });
    }

    private void Body_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = e.NewSize.Width;
        if (w <= 0) return;
        double available = WorkspaceTypography.Available(w);
        bool wide = available >= 588;
        GuestArt.Visibility = Visible(wide);
        GuestArt.Width = Math.Clamp(w * .34,190,274);
        GuestIntro.Margin = wide ? new Thickness(26,24,GuestArt.Width+34,24) : new Thickness(20);
        SyncCommands.Orientation = available < 390 ? Orientation.Vertical : Orientation.Horizontal;
        IdentityPhoto.Visibility = Visible(available >= 318);
        SetIdentityStyle(available);
    }

    private void SetIdentityStyle(double available)
    {
        string style = available < 480 ? "StealthStrongStyle" :
            IdentityTitle.Text.All(char.IsAscii) ? "StealthSubtitleLatinStyle" : "StealthSubtitleStyle";
        IdentityTitle.Style = (Style)Application.Current.Resources[style];
    }

    private void Reload(bool reset = false)
    {
        if (!Alive) return;
        try
        {
            var (account,state) = Service.LoadProfile();
            bool signed = account.IsSignedIn && !state.SessionRevoked;
            bool changed = _signed != signed || account.Email != _account.Email || account.EffectiveServerUrl != _account.EffectiveServerUrl;
            if (reset || changed || _state.LastSyncedRevision != state.LastSyncedRevision) _estimate = null;
            if (changed)
            {
                _overview = null;
                _offline = false;
                _reading?.Cancel();
            }
            _signed = signed;
            _account = account;
            _state = state;
            _different = signed && account.Protocol == 2 && account.VaultBound && !account.PasswordPending &&
                !Service.MatchesLocalVault(Service.CurrentAccount());
            _updating = true;
            if (reset || changed || !_editing)
            {
                _editing = false;
                IncludeBookmarks.IsOn = account.IncludeBookmarks;
                IncludeMedia.IsOn = account.IncludeMedia;
                AutoSync.IsOn = account.AutoSync;
            }
            AccountTabs.Visibility = RefreshAccount.Visibility = Visible(signed);
            if (signed && (reset || changed))
            {
                // Realize the SelectorBar first. Its initial layout otherwise selects item zero
                // over the consent tab when coming from the signed-out state.
                AccountTabs.UpdateLayout();
                AccountTabs.SelectedItem = !account.SyncEnabled || account.PasswordPending ? SyncTab : OverviewTab;
                AccountScroll.ChangeView(null,0,null,true);
            }
            GuestPanel.Visibility = Visible(!signed);
            GuestTitle.Text = state.SessionRevoked ? "请重新登录" : "在其他设备上继续";
            GuestDetail.Text = state.SessionRevoked
                ? "这台设备的登录已失效，自动同步已暂停。本机资料仍可使用。"
                : "登录后可同步收藏夹、网站组和加密媒体。你可以先查看范围，再决定是否开启。";
            SignInButton.Content = state.SessionRevoked ? "重新登录" : "登录 Stealth";
            var spaces = VaultSpaces.List();
            LocalSwitch.Visibility = Visible(spaces.Count > 1);
            LocalHeader.Text = spaces.FirstOrDefault(x=>x.IsCurrent)?.Title ?? "本机保险箱";
            if (signed)
            {
                IdentityTitle.Text = account.Email;
                SetIdentityStyle(WorkspaceTypography.Available(AccountBody.ActualWidth));
                IdentityPhoto.Initials = account.Email.Length > 0 ? account.Email[..1].ToUpperInvariant() : "S";
                IdentitySubtitle.Text = account.DeviceName + "  ·  " + (account.Protocol == 2 ? "邮箱已验证" : "旧版账号");
                bool separateLegacyService = account.UsesPreviousService;
                SwitchServicePanel.Visibility = Visible(separateLegacyService);
                MailboxRow.Description = separateLegacyService ? "当前连接旧版服务。使用同一邮箱验证后即可切换，新旧云端副本分开保存。"
                    : account.Protocol == 2 ? account.Email + " · 邮箱验证码" : account.Email + " · 旧版账号";
                UpgradeAccount.Visibility = Visible(account.Protocol != 2 || account.PasswordPending);
                UpgradeAccount.Content = separateLegacyService ? "切换到新版" : account.Protocol == 2 ? "重新验证" : "升级账号";
                ServiceRow.Description = account.EffectiveServerUrl;
                WebAccount.NavigateUri = new Uri(CloudSyncConfig.AccountCenterUrl);
                AdminConsole.NavigateUri = new Uri(CloudSyncConfig.AdminCenterUrl);
                WebAccount.Visibility = Visible(account.Protocol == 2 && CloudSyncConfig.IsOfficialService(account.EffectiveServerUrl));
                DrawStatus();
                DrawScope();
                DrawRemote();
                DrawHistory();
            }
            ShowSection(false);
        }
        catch (Exception ex) { Notice(CloudSyncService.UserMessage(ex),InfoBarSeverity.Error); }
        finally { _updating = false; }
    }

    private void TabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_updating || !Alive || sender.SelectedItem == null) return;
        ShowSection(true);
    }

    private void ShowSection(bool animate)
    {
        var selected = AccountTabs.SelectedItem;
        OverviewPanel.Visibility = Visible(_signed && selected == OverviewTab);
        LocalPanel.Visibility = Visible(!_signed || selected == OverviewTab);
        SyncPanel.Visibility = Visible(_signed && selected == SyncTab);
        DevicesPanel.Visibility = Visible(_signed && selected == DevicesTab);
        SecurityPanel.Visibility = Visible(_signed && selected == SecurityTab);
        HistoryPanel.Visibility = Visible(_signed && selected == HistoryTab);
        int index = AccountTabs.Items.IndexOf(selected);
        if (animate && index != _selected)
        {
            if (AccountNotice.Severity == InfoBarSeverity.Success) AccountNotice.IsOpen = false;
            AccountScroll.ChangeView(null,0,null,true);
            UiMotion.Reveal(AccountBody,index > _selected ? MotionCue.ContentForward : MotionCue.ContentBack);
        }
        _selected = index;
        if (_signed && selected == SyncTab && !_different && !_account.PasswordPending && _estimate == null && !_readingSize)
            _ = ReadSizeAsync();
    }

    private static string Size(long bytes) => bytes switch
    {
        >= 1000000000 => $"{bytes / 1000000000d:0.##} GB",
        >= 1000000 => $"{bytes / 1000000d:0.##} MB",
        >= 1000 => $"{bytes / 1000d:0.##} KB",
        _ => $"{bytes} B"
    };

    private static string When(DateTime? stamp) => stamp?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "暂无记录";

    private void DrawStatus()
    {
        bool active = Service.IsSyncing;
        bool blocked = _account.PasswordPending || _different || _state.Conflict;
        var title = blocked ? "同步已暂停" : !_account.SyncEnabled ? "尚未开启同步" : active ? "正在同步…"
            : !string.IsNullOrWhiteSpace(_state.LastError) ? "上次同步未完成"
            : _account.AutoSync ? "自动同步已开启" : "手动同步";
        SyncStatusRow.Title = title;
        SyncStatusRow.Description = _account.PasswordPending ? "请完成主密码更新。"
            : _different ? "账号绑定了另一套保险箱，本机资料保持独立。"
            : !_account.SyncEnabled ? "先选择同步内容，确认后才会上传。"
            : !string.IsNullOrWhiteSpace(_state.LastError) ? _state.LastError
            : _state.LastSyncedUtc.HasValue ? "上次同步  " + When(_state.LastSyncedUtc)
            : "尚未同步";
        MainSyncButton.Content = blocked ? "查看详情" : !_account.SyncEnabled ? "设置同步"
            : !string.IsNullOrWhiteSpace(_state.LastError) ? "重试" : "立即同步";
        MainSyncButton.IsEnabled = !active;
    }

    private async Task ReadSizeAsync()
    {
        if (!Alive || _readingSize) return;
        _readingSize = true;
        long limit = _overview?.MaxBlobBytes ?? _account.MaxBlobBytes;
        try
        {
            ScopeLimit.Visibility = Visibility.Collapsed;
            var estimate = await Task.Run(()=>Service.Estimate(limit),_life!.Token);
            if (Alive) _estimate = estimate;
        }
        catch (Exception ex)
        {
            if (Alive) Notice(CloudSyncService.UserMessage(ex),InfoBarSeverity.Warning);
        }
        finally
        {
            _readingSize = false;
            if (Alive) DrawScope();
        }
    }

    private void DrawScope()
    {
        bool pending = _account.PasswordPending;
        bool allowed = !pending && !_different;
        ScopeRows.Visibility = SyncCommands.Visibility = Visible(allowed);
        RestrictedSync.Visibility = Visible(!allowed);
        ScopeTitle.Text = pending ? "完成主密码更新" : _different ? "保留两套保险箱"
            : _account.SyncEnabled ? "同步内容" : "选择同步内容";
        ScopeHint.Text = pending ? "本机已使用新主密码，云端仍保留旧版本。"
            : _different ? "本机与云端保险箱的密钥不同，不会自动合并或覆盖。"
            : _account.SyncEnabled ? "云端只保存加密副本。更改范围后，点击下方按钮保存。"
            : "资料在本机加密，确认范围后才会同步。开启前可以随时返回。";
        ResolveAction.Content = pending ? "继续更新" : "单独恢复";
        Restriction.Title = pending ? "同步已暂停" : "恢复到独立保险箱";
        Restriction.Description = pending ? "使用原主密码验证云端副本，再用新主密码加密。"
            : "需要云端保险箱的原主密码，恢复后可以随时切换。";
        var estimate = _estimate;
        BookmarkRow.Description = estimate == null ? "收藏和网站组保存在同一目录中"
            : $"{estimate.Bookmarks} 条收藏  ·  {estimate.Groups} 个网站组" + (IncludeBookmarks.IsOn ? "" : "  ·  保留已有的云端副本");
        MediaRow.Description = estimate == null ? "正在统计本机内容…"
            : $"{estimate.Media} 个文件  ·  {Size(estimate.Bytes)}" + (IncludeMedia.IsOn ? "" : "  ·  不再传输，保留已有的云端副本");
        bool large = IncludeMedia.IsOn && estimate is { TooLarge:>0 };
        bool empty = !IncludeBookmarks.IsOn && !IncludeMedia.IsOn;
        bool failedSize = IncludeMedia.IsOn && !_readingSize && estimate == null;
        bool firstUploadTooLarge = !_account.SyncEnabled && !_account.VaultBound &&
            _overview?.Usage is { TotalBytes: 0, LimitBytes: long limit } &&
            (limit == 0 || IncludeMedia.IsOn && estimate?.Bytes >= limit);
        ScopeLimit.Visibility = Visible(allowed && (empty || large || failedSize || firstUploadTooLarge));
        ScopeLimit.Text = empty ? "请至少选择一类同步内容。"
            : large ? $"{estimate!.TooLarge} 个文件超出当前服务单文件上限 {Size(_overview?.MaxBlobBytes ?? _account.MaxBlobBytes)}。可先关闭媒体同步。"
            : firstUploadTooLarge ? "当前额度不足以完成首次同步。请调整范围或联系管理员增加额度，之后刷新用量。"
            : "暂时无法统计媒体文件，请刷新重试或关闭媒体同步。";
        if (_state.Conflict && !large && !empty)
        {
            ScopeLimit.Visibility = Visibility.Visible;
            ScopeLimit.Text = _state.LastError;
        }
        bool active = Service.IsSyncing;
        ScopeRows.IsHitTestVisible = !active;
        AutoSync.IsEnabled = IncludeBookmarks.IsEnabled = IncludeMedia.IsEnabled = !active;
        ApplyScope.Content = !_account.SyncEnabled ? "确认并开始同步" : _editing ? "保存并同步" : "立即同步";
        ApplyScope.IsEnabled = !active && !empty && !large && !firstUploadTooLarge && (!IncludeMedia.IsOn || estimate != null);
        Advanced.Visibility = Visible(_account.SyncEnabled && !_editing && !active);
        LaterButton.Visibility = Visible(!_account.SyncEnabled || _editing);
        LaterButton.Content = _account.SyncEnabled ? "放弃更改" : "暂不开启";
    }

    private void ScopeChanged(object sender, RoutedEventArgs e)
    {
        if (_updating || !Alive) return;
        _editing = IncludeBookmarks.IsOn != _account.IncludeBookmarks ||
            IncludeMedia.IsOn != _account.IncludeMedia || AutoSync.IsOn != _account.AutoSync;
        DrawScope();
    }

    private async Task ReadOverviewAsync()
    {
        if (!Alive || !_signed) return;
        _reading?.Cancel();
        using var cts = _reading = CancellationTokenSource.CreateLinkedTokenSource(_life!.Token);
        cts.CancelAfter(TimeSpan.FromSeconds(22));
        RefreshAccount.IsEnabled = false;
        try
        {
            var overview = await Service.GetOverviewAsync(cts.Token);
            if (!Alive || !ReferenceEquals(_reading,cts) || cts.IsCancellationRequested) return;
            if (!string.Equals(overview.Email,_account.Email,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("账号身份不匹配。");
            bool change = overview.MaxBlobBytes != (_overview?.MaxBlobBytes ?? _account.MaxBlobBytes);
            _overview = overview;
            _offline = false;
            DrawRemote();
            DrawScope();
            if (change)
            {
                _estimate = null;
                if (AccountTabs.SelectedItem == SyncTab && !_different) await ReadSizeAsync();
            }
        }
        catch (Exception ex)
        {
            if (Alive && ReferenceEquals(_reading,cts) && _signed && !Busy)
            {
                _offline = true;
                _overview = null;
                DrawRemote();
                if (ex is not UnauthorizedAccessException) Notice(CloudSyncService.UserMessage(ex),InfoBarSeverity.Warning);
            }
        }
        finally
        {
            if (ReferenceEquals(_reading,cts))
            {
                _reading = null;
                if (Alive) RefreshAccount.IsEnabled = true;
            }
        }
    }

    private static SettingRow Add(StackPanel panel, string glyph, string title, string description, Button? action=null)
    {
        var row = new SettingRow { Glyph=glyph,Title=title,Description=description,Editor=action };
        row.ShowDivider(panel.Children.Count > 0);
        panel.Children.Add(row);
        return row;
    }

    private void DrawRemote()
    {
        string fallback = _offline ? "无法连接，点击右上角刷新" : "正在读取…";
        DeviceList.Children.Clear();
        ActivityList.Children.Clear();
        var overview = _overview;
        var devices = overview?.Devices ?? [];
        DeviceHint.Text = "下线后，该设备将无法继续同步。保存在设备上的本机资料会保留。";
        var space = overview == null ? fallback : "已用 " + Size(overview.Usage.TotalBytes);
        AdminConsole.Visibility = Visible(overview?.Admin == true && _account.Protocol == 2 &&
            CloudSyncConfig.IsOfficialService(_account.EffectiveServerUrl));
        ScopeSpace.Visibility = Visibility.Collapsed;
        if (overview?.Usage is { LimitBytes: long limit, TotalBytes: long used } && used >= 0 && limit >= 0)
        {
            space += " / " + Size(limit) + (used >= limit ? "  ·  已达上限，仍可下载" : "  ·  剩余 " + Size(limit - used));
            ScopeSpaceText.Text = "云空间  ·  " + space;
            ScopeUsage.Value = limit == 0 ? 100 : Math.Min(100, 100d * used / limit);
            ScopeSpace.Visibility = Visibility.Visible;
        }
        StorageRow.Description = overview == null ? fallback : space
            + (string.IsNullOrWhiteSpace(overview.Storage) ? "" : "  ·  " + overview.Storage.ToUpperInvariant())
            + (overview.MaxBlobBytes > 0 ? "  ·  单文件上限 " + Size(overview.MaxBlobBytes) : "");
        DeviceCountRow.Description = overview == null ? fallback : $"{devices.Count} 台已登录  ·  本机 {_account.DeviceName}";
        RevokeOther.Visibility = Visible(devices.Any(d=>!d.IsCurrent));
        foreach (var device in devices.OrderByDescending(d=>d.IsCurrent).ThenByDescending(d=>d.LastSeenAtUtc))
        {
            Button? action = null;
            if (!device.IsCurrent || _account.Protocol == 2)
            {
                action = new Button { Content=device.IsCurrent ? "重命名" : "下线" };
                AutomationProperties.SetAutomationId(action,device.IsCurrent ? "RenameCurrent" : $"RemoveDevice{DeviceList.Children.Count}");
                AutomationProperties.SetName(action,action.Content + " " + device.DeviceName);
                action.Click += async (_,_)=>await ManageDeviceAsync(device);
            }
            string name = string.IsNullOrWhiteSpace(device.DeviceName) ? "未命名设备" : device.DeviceName;
            Add(DeviceList,"\uE7F8",name+(device.IsCurrent?"  ·  本机":""),
                "最近活动  " + When(device.LastSeenAtUtc) + (device.AppVersion is { Length:>0 } ? "  ·  " + device.AppVersion : ""),action);
        }
        if (devices.Count == 0) Add(DeviceList,"\uE7F8",overview == null ? fallback : "暂无设备信息","");
        foreach (var activity in overview?.Events ?? [])
        {
            string type = activity.Kind switch
            {
                "login" => "邮箱登录", "migrated" => "旧账号已升级", "revoke" => "设备下线",
                "rename" => "修改设备名称", "logout" => "退出登录", "bind" => "关联保险箱",
                "rotate" => "更新主密码", "revoke_others" => "下线其他设备", _ => "账号操作"
            };
            if (activity.HappenedAt is >= 0 and <= 253402300799)
                Add(ActivityList,"\uE946",type+"  ·  "+activity.Device,When(DateTimeOffset.FromUnixTimeSeconds(activity.HappenedAt).UtcDateTime));
        }
        if (ActivityList.Children.Count == 0) Add(ActivityList,"\uE946",overview == null ? fallback : "暂无账号活动","");
    }

    private void DrawHistory()
    {
        RecordList.Children.Clear();
        ClearRecords.Visibility = Visible(_state.History.Count > 0);
        foreach (var entry in _state.History)
            Add(RecordList,entry.Succeeded ? "\uE73E" : "\uE7BA",
                (entry.Direction switch
                {
                    "restore" => "换机恢复","initial-upload" => "首次同步","force-upload" or "upload" => "上传","download" => "下载","noop" => "已是最新",
                    "error" => "同步未完成", _ => "双向同步"
                }) + "  ·  " + When(entry.TimestampUtc), entry.Summary);
        if (RecordList.Children.Count == 0) Add(RecordList,"\uE81C","暂无同步记录","最近 20 条记录将显示在这里。");
    }

    private void Notice(string text, InfoBarSeverity severity=InfoBarSeverity.Informational)
    {
        if (!Alive) return;
        AccountNotice.Severity = severity;
        AccountNotice.Message = text;
        AccountNotice.IsOpen = true;
    }

    private async Task ProtectAsync(Func<Task> action)
    {
        if (Busy || !Alive) return;
        try { await action(); }
        catch (OperationCanceledException) when (!Alive) { }
        catch (Exception ex) { Notice(CloudSyncService.UserMessage(ex),InfoBarSeverity.Error); }
    }

    private async Task<bool> RunAsync(string label, Func<CancellationToken,IProgress<CloudSyncProgress>,Task> action,
        bool reset=false, bool canStop=true)
    {
        if (!Alive || Busy) return false;
        using var work = VaultWork.TryBegin(label);
        if (work == null) { Notice("还有其他任务正在处理保险箱，请稍后再试。"); return false; }
        using var cts = _operation = CancellationTokenSource.CreateLinkedTokenSource(_life!.Token,work.Token);
        _reading?.Cancel();
        MainWindow.Current?.SetPageNavigationBlocked(this,true);
        AccountTabs.IsEnabled = AccountScroll.IsEnabled = RefreshAccount.IsEnabled = false;
        AccountNotice.IsOpen = false;
        TransferLabel.Text = label;
        TransferProgress.IsIndeterminate = true;
        TransferStrip.Visibility = Visibility.Visible;
        StopAction.Visibility = Visible(canStop);
        StopAction.IsEnabled = true;
        bool complete = false;
        var progress = new Progress<CloudSyncProgress>(p=>
        {
            if (!Alive || !ReferenceEquals(_operation,cts) || cts.IsCancellationRequested) return;
            TransferLabel.Text = p.Message;
            if (double.IsFinite(p.Fraction))
            {
                TransferProgress.IsIndeterminate = false;
                TransferProgress.Value = Math.Clamp(p.Fraction,0,1);
                work.Report(p.Fraction);
            }
        });
        try
        {
            await action(cts.Token,progress);
            complete = true;
            return true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Notice("操作已停止。");
            return false;
        }
        catch (Exception ex)
        {
            Notice(CloudSyncService.UserMessage(ex),InfoBarSeverity.Error);
            return false;
        }
        finally
        {
            _operation = null;
            MainWindow.Current?.SetPageNavigationBlocked(this,false);
            if (Alive)
            {
                TransferProgress.IsIndeterminate = false;
                TransferStrip.Visibility = Visibility.Collapsed;
                AccountTabs.IsEnabled = AccountScroll.IsEnabled = RefreshAccount.IsEnabled = true;
                Reload(reset && complete);
                if (complete && _signed) _ = ReadOverviewAsync();
            }
        }
    }

    private async Task<bool> ConfirmAsync(string title, string text, string action)
    {
        if (!Alive) return false;
        var prompt = new ContentDialog
        {
            Title=title, XamlRoot=XamlRoot, CloseButtonText="取消", PrimaryButtonText=action,
            DefaultButton=ContentDialogButton.Close, Content=new TextBlock { Text=text, MaxWidth=348,TextWrapping=TextWrapping.Wrap }
        };
        return await WorkspaceDialogs.ShowAsync(prompt)==ContentDialogResult.Primary && Alive;
    }

    private async void SignIn_Click(object sender,RoutedEventArgs e) => await ProtectAsync(SignInAsync);

    private async void Upgrade_Click(object sender,RoutedEventArgs e) => await ProtectAsync(()=>AuthenticateAsync(true));
    private Task SignInAsync() => AuthenticateAsync(false);

    private async Task AuthenticateAsync(bool verifyCurrent)
    {
        var original = _account;
        bool switching = verifyCurrent && original.UsesPreviousService;
        var login = await AccountSignIn.ShowAsync(XamlRoot,false,original.Email,original.SignInServer,verifyCurrent,switching);
        if (login == null) return;
        var cfg = login.Account;
        bool saved = false;
        try
        {
            if (!Alive) return;
            if (verifyCurrent && (cfg == null || cfg.Protocol != 2 ||
                !string.Equals(cfg.Email,original.Email,StringComparison.OrdinalIgnoreCase) ||
                cfg.EffectiveServerUrl != original.SignInServer || _account.Email != original.Email ||
                _account.EffectiveServerUrl != original.EffectiveServerUrl))
                throw new InvalidOperationException("请使用当前账号验证邮箱。");
            if (cfg == null)
            {
                var legacyChoice = new ContentDialog
                {
                    Title = "连接旧版账号", XamlRoot = XamlRoot,
                    Content = new TextBlock
                    {
                        Text = "如果是同一套保险箱，可用当前主密钥验证并同步收藏夹、网站组和加密媒体。若云端是另一套保险箱，可输入原主密码单独恢复，保留两套资料。",
                        TextWrapping = TextWrapping.Wrap, MaxWidth = 348
                    },
                    PrimaryButtonText = "连接并同步", SecondaryButtonText = "单独恢复", CloseButtonText = "取消"
                };
                var choice = await WorkspaceDialogs.ShowAsync(legacyChoice);
                if (!Alive) return;
                if (choice == ContentDialogResult.Secondary)
                    await RecoverSeparateAsync(new() { Protocol = 1, Email = login.Email, ServerUrl = login.Server },false);
                else if (choice == ContentDialogResult.Primary)
                    await RunAsync("正在连接旧版账号…",(ct,p)=>Service.LoginAndSyncAsync(login.Email,login.Server,p,ct),true);
                return;
            }
            if (!Service.MatchesLocalVault(cfg) && !Service.CanResumeRotation(cfg))
            {
                var choice = new ContentDialog
                {
                    Title = "发现另一套保险箱", XamlRoot=XamlRoot,
                    Content = new TextBlock
                    {
                        Text = cfg.NeedsMigration
                            ? "本机资料不会被覆盖。恢复旧账号需要原主密码，也可以取消并继续使用本机保险箱。"
                            : "云端与本机使用不同的主密钥。单独恢复可保留两套资料，也可以仅登录账号，暂不同步。",
                        TextWrapping=TextWrapping.Wrap, MaxWidth=348
                    },
                    PrimaryButtonText = "单独恢复", SecondaryButtonText = cfg.NeedsMigration ? "" : "仅登录", CloseButtonText = "取消"
                };
                var result = await WorkspaceDialogs.ShowAsync(choice);
                if (!Alive || result == ContentDialogResult.None) return;
                if (result == ContentDialogResult.Primary)
                {
                    saved = await RecoverSeparateAsync(cfg,false);
                    return;
                }
            }
            else if (cfg.NeedsMigration && !await ConfirmAsync("升级旧版账号？",
                "将使用已解锁的本机保险箱验证身份。升级后将通过邮箱登录，旧版登录会失效。请先在其他设备保存好修改。","验证并升级")) return;
            saved = await RunAsync("正在保存登录状态…",(ct,_)=>Service.AttachAccountAsync(cfg,ct),reset:true);
            if (saved && Alive && !_account.SyncEnabled)
            {
                AccountTabs.SelectedItem = SyncTab;
                if (switching) Notice("已切换到新版。选择同步范围后，再确认是否上传本机资料。",InfoBarSeverity.Success);
            }
        }
        finally { if (!saved && cfg!=null) _ = CloudSyncService.AbandonLoginAsync(cfg); }
    }

    private async Task<bool> RecoverSeparateAsync(CloudSyncConfig cfg, bool attached)
    {
        string? password = await AccountSignIn.AskPasswordAsync(XamlRoot,false,"恢复到独立保险箱",
            "输入云端保险箱原主密码。下载完成后可选择切换，本机保险箱会原样保留。","单独恢复");
        if (string.IsNullOrEmpty(password) || !Alive) return false;
        VaultSpace? target = null;
        bool stored = false;
        bool complete = await RunAsync("正在准备独立保险箱…",async (ct,progress)=>
        {
            ct.ThrowIfCancellationRequested();
            target = VaultSpaces.Reserve();
            var vault = new VaultService(target.Root);
            var destination = new CloudSyncService(vault);
            try
            {
                if (cfg.Protocol == 1)
                    await destination.LoginAndRestoreNewDeviceAsync(cfg.Email,password,cfg.EffectiveServerUrl,progress,ct);
                else
                    await destination.RestoreAccountAsync(cfg,password,progress,ct);
                stored = true;
                if (attached) await Service.DetachTransferredSessionAsync(cfg);
            }
            finally { vault.Lock(); }
        },reset:true);
        if (complete && Alive && target != null)
        {
            Notice("云端资料已恢复到 " + target.Title + "。可在本机保险箱下切换。",InfoBarSeverity.Success);
            try { await VaultPicker.ShowAsync(XamlRoot,locked:false,target); }
            catch (Exception ex) { Notice(CloudSyncService.UserMessage(ex),InfoBarSeverity.Warning); }
        }
        return stored;
    }

    private async void Resolve_Click(object sender,RoutedEventArgs e) => await ProtectAsync(async () =>
    {
        if (_account.PasswordPending)
        {
            var old = await AccountSignIn.AskPasswordAsync(XamlRoot,false,"更新云端主密码",
                "使用原主密码验证云端资料。更新成功后，其他设备需要重新登录。","更新");
            if (!string.IsNullOrEmpty(old) && Alive && await RunAsync("正在更新云端主密码…",
                (ct,_)=>Service.RetryRotationAsync(old,ct),true))
                Notice("云端主密码已更新。",InfoBarSeverity.Success);
        }
        else if (_different) await RecoverSeparateAsync(Service.CurrentAccount(),true);
    });

    private async Task SynchronizeAsync(CloudSyncMode mode, bool apply)
    {
        if (_account.PasswordPending || _different || !apply && (!_account.SyncEnabled || _editing || _state.Conflict && mode == CloudSyncMode.SmartMerge))
        {
            AccountTabs.SelectedItem = SyncTab;
            return;
        }
        await RunAsync("正在准备同步…", async (ct,progress)=>
        {
            if (apply && (_editing || !_account.SyncEnabled))
            {
                await Service.ConfirmScopeAsync(AutoSync.IsOn,IncludeMedia.IsOn,ct,IncludeBookmarks.IsOn);
                _editing = false;
            }
            var result = await Service.SyncAsync(mode,progress,ct);
            Notice(result.Direction == "noop" ? "本机和云端已是最新。" : "同步完成。",InfoBarSeverity.Success);
        });
    }

    private async void MainSync_Click(object sender,RoutedEventArgs e) =>
        await ProtectAsync(()=>SynchronizeAsync(CloudSyncMode.SmartMerge,false));

    private async void ApplyScope_Click(object sender,RoutedEventArgs e) =>
        await ProtectAsync(()=>SynchronizeAsync(CloudSyncMode.SmartMerge,true));

    private void Later_Click(object sender,RoutedEventArgs e)
    {
        _editing = false;
        AccountNotice.IsOpen = false;
        Reload();
        AccountTabs.SelectedItem = OverviewTab;
    }

    private async void Upload_Click(object sender,RoutedEventArgs e) => await ProtectAsync(async ()=>
    {
        if (await ConfirmAsync("用本机版本替换云端？","同步范围内仅在云端的内容和修改会丢失。请先确认本机资料完整并做好备份。","替换云端"))
            await SynchronizeAsync(CloudSyncMode.ForceUpload,false);
    });

    private async void Download_Click(object sender,RoutedEventArgs e) => await ProtectAsync(async ()=>
    {
        if (await ConfirmAsync("用云端版本替换本机？","同步范围内尚未上传的修改会丢失。请先备份本机资料。","替换本机"))
            await SynchronizeAsync(CloudSyncMode.ForceDownload,false);
    });

    private async Task ManageDeviceAsync(CloudSyncDeviceSession device) => await ProtectAsync(async ()=>
    {
        if (device.IsCurrent)
        {
            var field = new TextBox { Header="本机名称",Text=device.DeviceName,MaxLength=64,MinWidth=240 };
            AutomationProperties.SetAutomationId(field,"NewDeviceName");
            var dialog = new ContentDialog
            {
                XamlRoot=XamlRoot,Title="重命名设备",Content=field,PrimaryButtonText="保存",
                DefaultButton=ContentDialogButton.Primary,CloseButtonText="取消"
            };
            field.TextChanged += (_,_)=>dialog.IsPrimaryButtonEnabled=!string.IsNullOrWhiteSpace(field.Text);
            dialog.Opened += (_,_)=>{field.Focus(FocusState.Programmatic);field.SelectAll();};
            if (await WorkspaceDialogs.ShowAsync(dialog)==ContentDialogResult.Primary && Alive)
            {
                string name = field.Text.Trim();
                if (name != device.DeviceName && await RunAsync("正在重命名…",(ct,_)=>Service.RenameDeviceAsync(name,ct)))
                    Notice("已更新本机名称。",InfoBarSeverity.Success);
            }
        }
        else if (await ConfirmAsync("下线这台设备？","“"+device.DeviceName+"” 将停止同步。下次使用需重新登录。","下线") &&
            await RunAsync("正在下线设备…",(ct,_)=>Service.RevokeDeviceSessionAsync(device.SessionId,ct)))
            Notice("设备已下线。",InfoBarSeverity.Success);
    });

    private async void RevokeOther_Click(object sender,RoutedEventArgs e) => await ProtectAsync(async ()=>
    {
        if (await ConfirmAsync("下线其他设备？","除本机以外，所有设备都需要重新登录才能继续同步。","下线其他设备"))
            await RunAsync("正在下线其他设备…",async (ct,_)=>
            {
                int count = await Service.RevokeOtherDeviceSessionsAsync(ct);
                Notice($"已下线 {count} 台设备。",InfoBarSeverity.Success);
            });
    });

    private async void SignOut_Click(object sender,RoutedEventArgs e) => await ProtectAsync(async ()=>
    {
        if (await ConfirmAsync("退出 Stealth 账号？","将清除本机登录信息并停止同步。已下载的资料仍在本机保险箱中。","退出登录"))
        {
            bool remote = false;
            if (await RunAsync("正在退出登录…",async (ct,_)=>remote = await Service.DisconnectAsync(ct),true,false))
                Notice(remote ? "本机已退出登录。" : "本机已退出。暂时无法确认云端下线，可在其他设备上移除此登录。",
                    remote ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
    });

    private async void ClearRecords_Click(object sender,RoutedEventArgs e) => await ProtectAsync(async ()=>
    {
        if (await ConfirmAsync("清除本机同步记录？","同步内容和其他设备上的记录会保留。","清除"))
            Service.ClearHistory();
    });

    private async void Refresh_Click(object sender,RoutedEventArgs e) => await ProtectAsync(async ()=>
    {
        AccountNotice.IsOpen = false;
        _estimate = null;
        Reload();
        await ReadOverviewAsync();
    });

    private void Stop_Click(object sender,RoutedEventArgs e)
    {
        StopAction.IsEnabled = false;
        TransferLabel.Text = "正在停止…";
        _operation?.Cancel();
    }

    private void ManageDevices_Click(object sender,RoutedEventArgs e) => AccountTabs.SelectedItem = DevicesTab;
    private void Password_Click(object sender,RoutedEventArgs e) => MainWindow.Current?.NavigateToPassword();
    private void Backup_Click(object sender,RoutedEventArgs e) => MainWindow.Current?.NavigateToBackup();
    private async void Switch_Click(object sender,RoutedEventArgs e) =>
        await ProtectAsync(()=>VaultPicker.ShowAsync(XamlRoot,locked:false));
}
