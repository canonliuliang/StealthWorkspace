using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Pages;
using StealthWorkspace.Services;

namespace StealthWorkspace
{
    public sealed partial class MainWindow
    {
        private async Task CheckWorkspaceVisualsAsync()
        {
            var vault = VaultService.Instance;
            if (!SmokeTest.UiSmoke || !AppPaths.HasDataRootOverride || vault.HasVault)
                throw new InvalidOperationException("Visual audit requires an empty isolated workspace.");
            async Task Capture(string name)
            {
                await Task.Delay(420);
                RootGrid.UpdateLayout();
                await UiCapture.SaveAsync(RootGrid, name + ".png");
                SmokeTest.Report(FormattableString.Invariant($"layout {name} shell={RootGrid.ActualWidth:F0}x{RootGrid.ActualHeight:F0} scale={RootGrid.XamlRoot.RasterizationScale:F2} highContrast={new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast}"));
            }
            await Capture("setup");
            await vault.InitializeVaultAsync("VisualTest#123");
            OnUnlocked();
            await WaitAboutAsync(() => NavFrame.Content is BrowserPage { IsLoaded: true }, "browser ready");
            LockWorkspace();
            await WaitAboutAsync(() => NavFrame.Content is LockPage { IsLoaded: true }, "locked vault");
            await Capture("unlock");
            var lockPage = (LockPage)NavFrame.Content;
            var password = (PasswordBox)lockPage.FindName("UnlockPasswordBox");
            SmokeTest.Report(FormattableString.Invariant($"unlock inputWidth={password.ActualWidth:F0} keyboardTarget={ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(RootGrid.XamlRoot), password)}"));
            using var verify = await vault.VerifyPasswordAsync("VisualTest#123");
            if (!vault.ApplyUnlock(verify)) throw new InvalidOperationException("Visual fixture unlock failed.");
            OnUnlocked();
            await WaitAboutAsync(() => NavFrame.Content is BrowserPage { IsLoaded: true }, "unlocked browser");
            var browser = (BrowserPage)NavFrame.Content;
            await using var site = new BrowserHttpFixture();
            foreach (int count in new[] { 3, 8, 18 })
            {
                browser.PrepareVisualAuditTabs(count, site.Address);
                await Capture("tabs-" + count);
                browser.ReportVisualAuditTabs();
            }
            await browser.CheckVisualCloseAsync();
            foreach (var (type, name) in new[] { (typeof(VaultPage), "vault"), (typeof(PlayerPage), "player"),
                (typeof(CleanerPage), "cleaner"), (typeof(SettingsPage), "settings") })
            {
                NavigateToPage(type, null, name, force: true);
                await WaitAboutAsync(() => NavFrame.Content is Page p && p.GetType() == type && p.IsLoaded, name);
                await Capture(name);
            }
            string file = Path.Combine(Path.GetDirectoryName(SmokeTest.OutputPath!)!, "synthetic-audit-image.png");
            await MediaAcceptance.CreateImageAsync(file, 480, 320, Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId);
            var image = await vault.ImportFileAsync(file, false);
            await vault.SaveCollectionAsync("设计参考与工作区界面记录", [image.Id]);
            NavigateToVault();
            await WaitAboutAsync(() => NavFrame.Content is VaultPage { IsLoaded: true }, "populated library");
            var gallery = (VaultPage)NavFrame.Content;
            var selector = (ComboBox)gallery.FindName("CollectionSelector");
            await WaitAboutAsync(() => selector.Items.Count == 1, "saved collection listed");
            selector.SelectedIndex = 0;
            await Capture("vault-collection");
            var stats = (TextBlock)gallery.FindName("StatsSummaryText");
            SmokeTest.Report(FormattableString.Invariant($"library width={gallery.ActualWidth:F0} collectionRow={Grid.GetRow(selector)} summaryWidth={stats.ActualWidth:F0}"));
            NavigateToPlayer(image);
            await WaitAboutAsync(() => NavFrame.Content is PlayerPage { IsImageReady: true }, "sample image");
            await Capture("player-image");
            LockWorkspace();
            SmokeTest.Report("visual audit complete");
        }
    }
}

namespace StealthWorkspace.Pages
{
    public sealed partial class BrowserPage
    {
        internal void PrepareVisualAuditTabs(int count, string address)
        {
            while (BrowserTabView.TabItems.Count < count)
            {
                int index = BrowserTabView.TabItems.Count;
                string title = new[] { "工作进度与待办事项", "Windows 界面设计参考", "家庭相册与周末安排" }[index % 3];
                CreateNewTab(select: false, savedTab: new BookmarkItem { Title = title + " " + index, Url = $"{address}/visual/{index}" });
            }
        }

        internal async Task CheckVisualCloseAsync()
        {
            var last = (TabViewItem)BrowserTabView.TabItems[^1];
            BrowserTabView.SelectedItem = last;
            await WaitAuditAsync(() => last.IsLoaded && last.IsSelected, 5000);
            if (!last.Focus(FocusState.Keyboard)) throw new InvalidOperationException("Last tab refused keyboard focus.");
            await Task.Delay(200);
            var close = Find<Button>(last, "CloseButton");
            if (close is not { Visibility: Visibility.Visible } || close.ActualWidth < 32 || close.ActualHeight < 32)
                throw new InvalidOperationException("Selected tab has no accessible close target.");
            var list = Find<ListView>(BrowserTabView, "TabListView")
                ?? throw new InvalidOperationException("Tab list viewport missing.");
            var viewport = Find<ScrollViewer>(list, "ScrollViewer")
                ?? throw new InvalidOperationException("Tab scroll viewport missing.");
            var closeBounds = close.TransformToVisual(viewport).TransformBounds(
                new Windows.Foundation.Rect(0, 0, close.ActualWidth, close.ActualHeight));
            if (closeBounds.Left < -1 || closeBounds.Right > viewport.ActualWidth + 1)
                throw new InvalidOperationException($"Selected tab close outside viewport ({closeBounds} within {viewport.ActualWidth}).");
            int count = BrowserTabView.TabItems.Count;
            MediaAcceptance.Invoke(close);
            await WaitAuditAsync(() => BrowserTabView.TabItems.Count == count - 1, 5000);
            SmokeTest.Report("tab input: selected last tab in overflow, focused header and invoked native close");
        }

        private static T? Find<T>(DependencyObject root, string name) where T : FrameworkElement
        {
            if (root is T found && found.Name == name) return found;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                if (Find<T>(VisualTreeHelper.GetChild(root, i), name) is { } match) return match;
            return null;
        }

        internal void ReportVisualAuditTabs()
        {
            foreach (TabViewItem tab in BrowserTabView.TabItems.OfType<TabViewItem>().Take(3))
            {
                var box = Find<Grid>(tab, "TabContainer");
                var close = Find<Button>(tab, "CloseButton");
                if (box == null || close == null) throw new InvalidOperationException("Tab header template missing.");
                if (BrowserTabView.TabItems.Count >= 8 && box.ColumnDefinitions[1].ActualWidth < 60)
                    throw new InvalidOperationException("Tab title lost its readable region.");
                SmokeTest.Report(FormattableString.Invariant($"tab count={BrowserTabView.TabItems.Count} selected={tab.IsSelected} width={tab.ActualWidth:F1} titleArea={box.ColumnDefinitions[1].ActualWidth:F1} close={close.Visibility} closeWidth={close.ActualWidth:F1}"));
            }
        }
    }
}
