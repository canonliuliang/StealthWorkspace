using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Services;
using StealthWorkspace.Services.CloudSync;

namespace StealthWorkspace.Controls;

/// <summary>
/// Fluent 2 dialog for inspecting Stealth Cloud Sync overview, managing signed-in devices
/// (with remote revocation), and reviewing recent sync history details.
/// Uses inline Flyout confirmations rather than nested ContentDialogs.
/// </summary>
internal static class CloudSyncDetailsDialog
{
    internal static async Task ShowAsync(XamlRoot xamlRoot)
    {
        if (xamlRoot == null || VaultService.Instance.IsDecoyMode) return;

        using var cts = new CancellationTokenSource();
        var (initialConfig, initialState) = CloudSyncService.Instance.LoadProfile();

        bool isDarkTheme = (xamlRoot.Content as FrameworkElement)?.ActualTheme == ElementTheme.Dark;
        Brush? ThemeBrush(string key) => ResolveThemeBrush(isDarkTheme, key);

        // --- Top Account & Storage Banner ---
        var emailText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(initialConfig.Email) ? "未登录" : initialConfig.Email,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var storageModeText = new TextBlock
        {
            Text = "正在查询云端存储与设备状态…",
            Style = ResourceStyle("StealthCaptionStyle")
        };

        var refreshRing = new ProgressRing
        {
            Width = 16,
            Height = 16,
            IsActive = false,
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center
        };
        var refreshBtn = new Button
        {
            Padding = new Thickness(10, 5, 10, 5),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = "\uE72C", FontSize = 12 },
                    new TextBlock { Text = "刷新", FontSize = 12.5 }
                }
            }
        };

        var headerGrid = new Grid { ColumnSpacing = 12 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var headerLeft = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        headerLeft.Children.Add(emailText);
        headerLeft.Children.Add(storageModeText);
        headerGrid.Children.Add(headerLeft);
        Grid.SetColumn(refreshRing, 1);
        headerGrid.Children.Add(refreshRing);
        Grid.SetColumn(refreshBtn, 2);
        headerGrid.Children.Add(refreshBtn);

        // --- 3 KPI Cards ---
        var (usageCard, usageValue, usageSub) = BuildKpiCard("云端占用", "—", "等待查询", ThemeBrush);
        var (revCard, revValue, revSub) = BuildKpiCard(
            "同步版本",
            initialState.LastSyncedRevision > 0 ? $"#{initialState.LastSyncedRevision}" : "未同步",
            initialState.LastSyncedUtc.HasValue
                ? $"本机 {initialState.LastSyncedUtc.Value.ToLocalTime():MM-dd HH:mm}"
                : "尚无同步记录",
            ThemeBrush);
        var (devCard, devValue, devSub) = BuildKpiCard(
            "已登录设备",
            "—",
            $"本机：{initialConfig.DeviceName}",
            ThemeBrush);

        var kpiGrid = new Grid { ColumnSpacing = 10 };
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(usageCard, 0);
        Grid.SetColumn(revCard, 1);
        Grid.SetColumn(devCard, 2);
        kpiGrid.Children.Add(usageCard);
        kpiGrid.Children.Add(revCard);
        kpiGrid.Children.Add(devCard);

        // --- Inline Status Banner ---
        var statusBanner = new InfoBar
        {
            IsOpen = false,
            IsClosable = true,
            Severity = InfoBarSeverity.Informational
        };

        // --- Tabs ---
        var devicesTab = new SelectorBarItem { Text = "已登录设备", Tag = "devices", IsSelected = true };
        var historyTab = new SelectorBarItem { Text = "同步状态明细", Tag = "history" };
        var tabBar = new SelectorBar { Margin = new Thickness(-8, 0, 0, 0) };
        tabBar.Items.Add(devicesTab);
        tabBar.Items.Add(historyTab);

        // --- Devices Panel ---
        var devicesListPanel = new StackPanel { Spacing = 8 };
        var revokeOthersBtn = new Button
        {
            Content = "下线其他全部设备",
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var devicesFooterText = new TextBlock
        {
            Text = "远程下线某台设备后，该设备的同步会话将立即失效；不会删除该设备本机已解密或保存的保险箱文件。",
            Style = ResourceStyle("StealthCaptionStyle"),
            TextWrapping = TextWrapping.Wrap
        };
        var devicesSection = new StackPanel { Spacing = 10 };
        devicesSection.Children.Add(devicesListPanel);
        devicesSection.Children.Add(revokeOthersBtn);
        devicesSection.Children.Add(devicesFooterText);

        // --- History Panel ---
        var historyListPanel = new StackPanel { Spacing = 8 };
        var clearHistoryBtn = new Button
        {
            Content = "清空本机记录",
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            Visibility = Visibility.Collapsed
        };
        var historyHeaderGrid = new Grid { ColumnSpacing = 8 };
        historyHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        historyHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var historyHint = new TextBlock
        {
            Text = "保留最近 20 条本机同步明细（离线也可查看，加密保存于本机配置）。",
            Style = ResourceStyle("StealthCaptionStyle"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        historyHeaderGrid.Children.Add(historyHint);
        Grid.SetColumn(clearHistoryBtn, 1);
        historyHeaderGrid.Children.Add(clearHistoryBtn);

        var historySection = new StackPanel { Spacing = 10, Visibility = Visibility.Collapsed };
        historySection.Children.Add(historyHeaderGrid);
        historySection.Children.Add(historyListPanel);

        var tabScroll = new ScrollViewer
        {
            MaxHeight = 330,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 6, 0),
            Content = new StackPanel
            {
                Children = { devicesSection, historySection }
            }
        };

        var root = new StackPanel { Spacing = 12, MinWidth = 520 };
        root.Children.Add(headerGrid);
        root.Children.Add(kpiGrid);
        root.Children.Add(statusBanner);
        root.Children.Add(tabBar);
        root.Children.Add(tabScroll);

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "云端同步 · 设备与明细",
            Content = root,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close
        };
        dialog.Resources["ContentDialogMaxWidth"] = 620d;

        bool isBusy = false;
        CloudSyncOverview? lastOverview = null;

        void ShowBanner(string message, InfoBarSeverity severity)
        {
            statusBanner.Message = message;
            statusBanner.Severity = severity;
            statusBanner.IsOpen = true;
        }

        void RenderHistory()
        {
            var (_, state) = CloudSyncService.Instance.LoadProfile();
            historyListPanel.Children.Clear();
            historyTab.Text = state.History.Count > 0 ? $"同步状态明细 ({state.History.Count})" : "同步状态明细";
            clearHistoryBtn.Visibility = state.History.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            if (state.History.Count == 0)
            {
                historyListPanel.Children.Add(BuildEmptyCard("暂无同步记录", "执行一次同步后，此处将记录每次同步的方向、版本、传输体积与结果。", ThemeBrush));
                return;
            }

            foreach (CloudSyncHistoryEntry entry in state.History)
                historyListPanel.Children.Add(BuildHistoryCard(entry, ThemeBrush));
        }

        void RenderDevices(CloudSyncOverview? overview, string? errorMessage = null)
        {
            devicesListPanel.Children.Clear();
            revokeOthersBtn.Visibility = Visibility.Collapsed;

            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                devicesListPanel.Children.Add(BuildEmptyCard("无法读取云端设备列表", errorMessage, ThemeBrush));
                return;
            }

            if (overview == null)
            {
                devicesListPanel.Children.Add(BuildEmptyCard("正在连接云端…", "请稍候，正在拉取空间占用与活跃设备列表。", ThemeBrush));
                return;
            }

            devicesTab.Text = $"已登录设备 ({overview.Devices.Count})";

            // Update KPI cards
            string storageLabel = string.Equals(overview.Storage, "r2", StringComparison.OrdinalIgnoreCase)
                ? "Cloudflare R2 · 无单文件限制"
                : $"Cloudflare D1 · 单文件上限 {Math.Max(1, overview.MaxBlobBytes / (1024 * 1024))} MB";
            storageModeText.Text = storageLabel;

            usageValue.Text = FormatBytes(overview.Usage.TotalBytes);
            usageSub.Text = overview.Usage.BlobCount > 0
                ? $"{overview.Usage.BlobCount} 个媒体块 · 目录 {FormatBytes(overview.Usage.MetaBytes)}"
                : (overview.Usage.MetaBytes > 0 ? $"仅目录与收藏 ({FormatBytes(overview.Usage.MetaBytes)})" : "云端暂无数据");

            var (_, localState) = CloudSyncService.Instance.LoadProfile();
            revValue.Text = overview.Revision > 0 ? $"#{overview.Revision}" : "未同步";
            if (overview.Revision > 0 && localState.LastSyncedRevision == overview.Revision)
                revSub.Text = $"本机已同步至最新 · {FormatShortTime(overview.Usage.LastUpdatedAtUtc)}";
            else if (overview.Revision > localState.LastSyncedRevision)
                revSub.Text = $"云端领先（本机 #{localState.LastSyncedRevision}）";
            else
                revSub.Text = localState.LastSyncedUtc.HasValue
                    ? $"本机同步于 {FormatShortTime(localState.LastSyncedUtc)}"
                    : "尚未同步";

            devValue.Text = $"{overview.Devices.Count} 台";
            int otherCount = overview.Devices.Count(d => !d.IsCurrent);
            devSub.Text = otherCount > 0 ? $"含本机与其他 {otherCount} 台设备" : "仅当前设备已登录";

            if (overview.Devices.Count == 0)
            {
                devicesListPanel.Children.Add(BuildEmptyCard("暂无活跃会话", "当前账号下没有其他有效登录会话。", ThemeBrush));
                return;
            }

            foreach (CloudSyncDeviceSession device in overview.Devices)
            {
                devicesListPanel.Children.Add(BuildDeviceCard(device, ThemeBrush, async targetSession =>
                {
                    if (isBusy) return;
                    isBusy = true;
                    refreshBtn.IsEnabled = false;
                    refreshRing.IsActive = true;
                    refreshRing.Visibility = Visibility.Visible;
                    try
                    {
                        await CloudSyncService.Instance.RevokeDeviceSessionAsync(targetSession.SessionId, cts.Token);
                        ShowBanner($"已远程下线设备「{targetSession.DeviceName}」。", InfoBarSeverity.Success);
                        await LoadOverviewAsync(silentBanner: true);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        ShowBanner("远程下线失败：" + ex.Message, InfoBarSeverity.Error);
                    }
                    finally
                    {
                        isBusy = false;
                        refreshBtn.IsEnabled = true;
                        refreshRing.IsActive = false;
                        refreshRing.Visibility = Visibility.Collapsed;
                    }
                }));
            }

            if (otherCount > 0)
            {
                revokeOthersBtn.Content = $"下线其他全部设备 ({otherCount})";
                revokeOthersBtn.Visibility = Visibility.Visible;
            }
        }

        async Task LoadOverviewAsync(bool silentBanner = false)
        {
            if (isBusy && !silentBanner) return;
            bool ownBusy = !isBusy;
            if (ownBusy)
            {
                isBusy = true;
                refreshBtn.IsEnabled = false;
                refreshRing.IsActive = true;
                refreshRing.Visibility = Visibility.Visible;
            }
            if (!silentBanner) statusBanner.IsOpen = false;

            try
            {
                lastOverview = await CloudSyncService.Instance.GetOverviewAsync(cts.Token);
                RenderDevices(lastOverview);
                RenderHistory();
            }
            catch (OperationCanceledException) { }
            catch (UnauthorizedAccessException ex)
            {
                lastOverview = null;
                storageModeText.Text = "登录状态已失效";
                devValue.Text = "需重登";
                RenderDevices(null, ex.Message);
                RenderHistory();
                ShowBanner(ex.Message, InfoBarSeverity.Warning);
            }
            catch (Exception ex)
            {
                lastOverview = null;
                storageModeText.Text = "离线或云端暂不可达";
                RenderDevices(null, ex.Message + "（你仍可切换到「同步状态明细」查看本机历史记录。）");
                RenderHistory();
                ShowBanner("获取云端设备信息失败：" + ex.Message, InfoBarSeverity.Error);
            }
            finally
            {
                if (ownBusy)
                {
                    isBusy = false;
                    refreshBtn.IsEnabled = true;
                    refreshRing.IsActive = false;
                    refreshRing.Visibility = Visibility.Collapsed;
                }
            }
        }

        // Attach Flyout confirmation to "下线其他全部设备"
        AttachConfirmFlyout(
            revokeOthersBtn,
            "下线其他全部设备？",
            "除当前电脑外，该账号在其他所有电脑上的登录状态将立即失效，需重新输入邮箱与主密码登录。",
            "确认全部下线",
            async () =>
            {
                if (isBusy) return;
                isBusy = true;
                refreshBtn.IsEnabled = false;
                refreshRing.IsActive = true;
                refreshRing.Visibility = Visibility.Visible;
                try
                {
                    int revoked = await CloudSyncService.Instance.RevokeOtherDeviceSessionsAsync(cts.Token);
                    ShowBanner(revoked > 0 ? $"已远程下线 {revoked} 台其他设备。" : "当前没有其他在线设备。", InfoBarSeverity.Success);
                    await LoadOverviewAsync(silentBanner: true);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    ShowBanner("批量下线失败：" + ex.Message, InfoBarSeverity.Error);
                }
                finally
                {
                    isBusy = false;
                    refreshBtn.IsEnabled = true;
                    refreshRing.IsActive = false;
                    refreshRing.Visibility = Visibility.Collapsed;
                }
            });

        // Attach Flyout confirmation to "清空本机记录"
        AttachConfirmFlyout(
            clearHistoryBtn,
            "清空本机同步明细？",
            "仅清除此处显示的本机历史记录，不会影响云端数据或本机加密保险箱。",
            "确认清空",
            () =>
            {
                CloudSyncService.Instance.ClearHistory();
                RenderHistory();
                ShowBanner("已清空本机同步历史记录。", InfoBarSeverity.Informational);
                return Task.CompletedTask;
            });

        tabBar.SelectionChanged += (_, _) =>
        {
            bool showDevices = ReferenceEquals(tabBar.SelectedItem, devicesTab);
            devicesSection.Visibility = showDevices ? Visibility.Visible : Visibility.Collapsed;
            historySection.Visibility = showDevices ? Visibility.Collapsed : Visibility.Visible;
            UiMotion.Reveal(showDevices ? devicesSection : historySection, MotionCue.Fade);
        };

        refreshBtn.Click += async (_, _) => await LoadOverviewAsync();

        dialog.Opened += async (_, _) =>
        {
            RenderHistory();
            RenderDevices(null);
            await LoadOverviewAsync();
        };
        dialog.Closed += (_, _) => cts.Cancel();

        await WorkspaceDialogs.ShowAsync(dialog);
    }

    private static (Border Card, TextBlock Value, TextBlock Subtitle) BuildKpiCard(
        string title,
        string initialValue,
        string initialSub,
        Func<string, Brush?> brush)
    {
        var titleBlock = new TextBlock
        {
            Text = title,
            Style = ResourceStyle("StealthCaptionStyle")
        };
        var valueBlock = new TextBlock
        {
            Text = initialValue,
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var subBlock = new TextBlock
        {
            Text = initialSub,
            Style = ResourceStyle("StealthCaptionStyle"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var card = new Border
        {
            Background = brush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = brush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Child = new StackPanel
            {
                Spacing = 3,
                Children = { titleBlock, valueBlock, subBlock }
            }
        };
        return (card, valueBlock, subBlock);
    }

    private static Border BuildDeviceCard(
        CloudSyncDeviceSession device,
        Func<string, Brush?> brush,
        Func<CloudSyncDeviceSession, Task> onRevoke)
    {
        var iconBox = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(8),
            Background = brush(device.IsCurrent ? "StealthBrandSubtleBrush" : "SubtleFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new FontIcon
            {
                Glyph = "\uE7F4",
                FontSize = 16,
                Foreground = brush(device.IsCurrent ? "StealthBrandBrush" : "TextFillColorPrimaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(device.DeviceName) ? "Windows 设备" : device.DeviceName,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        if (device.IsCurrent)
        {
            titleRow.Children.Add(new Border
            {
                Background = brush("StealthBrandSubtleBrush"),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "当前设备",
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = brush("StealthBrandBrush")
                }
            });
        }

        if (!string.IsNullOrWhiteSpace(device.AppVersion))
        {
            titleRow.Children.Add(new Border
            {
                Background = brush("SubtleFillColorSecondaryBrush"),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = device.AppVersion,
                    FontSize = 11,
                    Foreground = brush("TextFillColorSecondaryBrush")
                }
            });
        }

        var metaParts = new List<string>();
        if (device.LastSeenAtUtc.HasValue)
            metaParts.Add("最近活跃：" + FormatFullTime(device.LastSeenAtUtc));
        if (device.CreatedAtUtc.HasValue)
            metaParts.Add("登录于：" + FormatShortTime(device.CreatedAtUtc));
        if (device.ExpiresAtUtc.HasValue)
            metaParts.Add("有效至：" + device.ExpiresAtUtc.Value.ToLocalTime().ToString("MM-dd", CultureInfo.CurrentCulture));

        var infoStack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        infoStack.Children.Add(titleRow);
        infoStack.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", metaParts),
            Style = ResourceStyle("StealthCaptionStyle"),
            TextWrapping = TextWrapping.Wrap
        });

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(iconBox, 0);
        Grid.SetColumn(infoStack, 1);
        grid.Children.Add(iconBox);
        grid.Children.Add(infoStack);

        if (!device.IsCurrent)
        {
            var revokeBtn = new Button
            {
                Content = "下线",
                Padding = new Thickness(12, 5, 12, 5),
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            AttachConfirmFlyout(
                revokeBtn,
                $"下线「{device.DeviceName}」？",
                "该设备上的云端同步令牌将立即失效，后续需要重新登录才能继续同步。",
                "确认下线",
                () => onRevoke(device));
            Grid.SetColumn(revokeBtn, 2);
            grid.Children.Add(revokeBtn);
        }

        return new Border
        {
            Background = brush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = brush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Child = grid
        };
    }

    private static Border BuildHistoryCard(CloudSyncHistoryEntry entry, Func<string, Brush?> brush)
    {
        var (glyph, label, isError) = DescribeDirection(entry);
        var icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = 14,
            Foreground = brush(isError ? "SystemFillColorCriticalBrush" : "StealthBrandBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0)
        };

        var topRow = new Grid { ColumnSpacing = 8 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        badges.Children.Add(new Border
        {
            Background = brush(isError ? "SystemFillColorCriticalBackgroundBrush" : "StealthBrandSubtleBrush"),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 1, 6, 2),
            Child = new TextBlock
            {
                Text = label,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = brush(isError ? "SystemFillColorCriticalBrush" : "StealthBrandBrush")
            }
        });
        if (entry.Revision > 0)
        {
            badges.Children.Add(new TextBlock
            {
                Text = $"版本 #{entry.Revision}",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        topRow.Children.Add(badges);

        var timeBlock = new TextBlock
        {
            Text = entry.TimestampUtc.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.CurrentCulture),
            Style = ResourceStyle("StealthCaptionStyle"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(timeBlock, 1);
        topRow.Children.Add(timeBlock);

        var contentStack = new StackPanel { Spacing = 4 };
        contentStack.Children.Add(topRow);
        if (!string.IsNullOrWhiteSpace(entry.Summary))
        {
            contentStack.Children.Add(new TextBlock
            {
                Text = entry.Summary,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = brush(isError ? "SystemFillColorCriticalBrush" : "TextFillColorPrimaryBrush")
            });
        }

        if (entry.Succeeded)
        {
            var stats = new List<string>();
            if (entry.UploadedBlobs > 0)
                stats.Add($"上传 {entry.UploadedBlobs} 个媒体 ({FormatBytes(entry.UploadedBytes)})");
            if (entry.DownloadedBlobs > 0)
                stats.Add($"下载 {entry.DownloadedBlobs} 个媒体 ({FormatBytes(entry.DownloadedBytes)})");
            if (entry.DeletedRemoteBlobs > 0)
                stats.Add($"清理 {entry.DeletedRemoteBlobs} 个旧块");
            if (entry.TotalBookmarks > 0 || entry.TotalMediaItems > 0)
                stats.Add($"快照：{entry.TotalBookmarks} 条收藏 · {entry.TotalMediaItems} 个媒体");
            if (stats.Count > 0)
            {
                contentStack.Children.Add(new TextBlock
                {
                    Text = string.Join(" · ", stats),
                    Style = ResourceStyle("StealthCaptionStyle"),
                    TextWrapping = TextWrapping.Wrap
                });
            }
        }

        var rowGrid = new Grid { ColumnSpacing = 10 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(icon, 0);
        Grid.SetColumn(contentStack, 1);
        rowGrid.Children.Add(icon);
        rowGrid.Children.Add(contentStack);

        return new Border
        {
            Background = brush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = brush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9, 12, 9),
            Child = rowGrid
        };
    }

    private static Border BuildEmptyCard(string title, string detail, Func<string, Brush?> brush) => new()
    {
        Background = brush("CardBackgroundFillColorDefaultBrush"),
        BorderBrush = brush("CardStrokeColorDefaultBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(16, 14, 16, 14),
        Child = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold },
                new TextBlock { Text = detail, Style = ResourceStyle("StealthCaptionStyle"), TextWrapping = TextWrapping.Wrap }
            }
        }
    };

    private static void AttachConfirmFlyout(Button trigger, string title, string message, string confirmLabel, Func<Task> onConfirm)
    {
        var flyout = new Flyout();
        var confirmBtn = new Button
        {
            Content = confirmLabel,
            Style = ResourceStyle("DestructiveButtonStyle") ?? ResourceStyle("AccentButtonStyle")
        };
        var cancelBtn = new Button { Content = "取消" };
        confirmBtn.Click += async (_, _) =>
        {
            flyout.Hide();
            await onConfirm();
        };
        cancelBtn.Click += (_, _) => flyout.Hide();

        flyout.Content = new StackPanel
        {
            Spacing = 10,
            MaxWidth = 280,
            Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = message, Style = ResourceStyle("StealthCaptionStyle"), TextWrapping = TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { confirmBtn, cancelBtn }
                }
            }
        };
        trigger.Flyout = flyout;
    }

    private static (string Glyph, string Label, bool IsError) DescribeDirection(CloudSyncHistoryEntry entry)
    {
        if (!entry.Succeeded || string.Equals(entry.Direction, "error", StringComparison.OrdinalIgnoreCase))
            return ("\uE783", "同步异常", true);
        return entry.Direction switch
        {
            "initial-upload" => ("\uE898", "首次上传", false),
            "upload" => ("\uE898", "增量上传", false),
            "force-upload" => ("\uE898", "强制覆盖云端", false),
            "download" => ("\uE896", "拉取更新", false),
            "restore" => ("\uE896", "云端恢复", false),
            "merged" => ("\uE895", "双向合并", false),
            "noop" => ("\uE73E", "已是最新", false),
            _ => ("\uE895", "同步完成", false)
        };
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        int i = 0;
        while (value >= 1024.0 && i < units.Length - 1)
        {
            value /= 1024.0;
            i++;
        }
        return i == 0 ? $"{bytes} B" : $"{value:0.##} {units[i]}";
    }

    private static string FormatFullTime(DateTime? utc) =>
        utc.HasValue ? utc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) : "—";

    private static string FormatShortTime(DateTime? utc) =>
        utc.HasValue ? utc.Value.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.CurrentCulture) : "—";

    private static Style? ResourceStyle(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? val) ? val as Style : null;

    internal static Brush? ResolveThemeBrush(bool isDarkTheme, string key)
    {
        string themeKey = isDarkTheme ? "Dark" : "Light";
        if (Application.Current.Resources.ThemeDictionaries.TryGetValue(themeKey, out object? dictObj) &&
            dictObj is ResourceDictionary themeDict &&
            themeDict.TryGetValue(key, out object? themedVal) &&
            themedVal is Brush themedBrush)
        {
            return themedBrush;
        }
        return Application.Current.Resources.TryGetValue(key, out object? val) ? val as Brush : null;
    }
}
