using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace StealthWorkspace.Services;

internal static class WorkspaceDialogs
{
    // Informational panels put dismiss next to the heading. Confirmation dialogs keep
    // their native command bar and the caller's explicit safe default.
    internal static ContentDialog Details(XamlRoot host, string title, FrameworkElement body)
    {
        var dialog = new ContentDialog { XamlRoot = host };
        dialog.Resources["ContentDialogMinHeight"] = 112d;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(dialog, title);
        var panel = new Grid { RowSpacing = 12, ColumnSpacing = 12 };
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        panel.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        panel.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        panel.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.Resources["PanelTitleStyle"] });
        var close = new Button { Name = "DismissDetails", Style = (Style)Application.Current.Resources["PanelDismissStyle"] };
        close.Click += (_, _) => dialog.Hide();
        Grid.SetColumn(close, 1);
        panel.Children.Add(close);
        Grid.SetRow(body, 1);
        Grid.SetColumnSpan(body, 2);
        panel.Children.Add(body);
        dialog.Content = panel;
        return dialog;
    }

    // Dialogs in this workspace are created in code and shown as native popups.
    // Track the ShowAsync lifetime: a newly requested popup may not be in the
    // visual tree yet, and a button's result may still be waiting for its exit.
    private sealed class Presentation(ContentDialog dialog)
    {
        internal ContentDialog Dialog { get; } = dialog;
        internal double Opacity { get; } = dialog.Opacity;
        internal bool WasHitTestVisible { get; } = dialog.IsHitTestVisible;
        internal bool Dismissed { get; set; }
        internal bool Closing { get; set; }
        internal TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Both presentation and lock handling execute on the window's UI thread.
    private static readonly List<Presentation> Active = new();
    private static long _privacyGeneration;

    internal static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog, Func<bool>? canShowAfterClosing = null, bool allowOnLockPage = false)
    {
        long generation = _privacyGeneration;
        var shell = MainWindow.Current;
        var child = BrowserWindow.ForRoot(dialog.XamlRoot);
        if (shell == null || dialog.XamlRoot == null || (child == null && !ReferenceEquals(dialog.XamlRoot, shell.Content.XamlRoot)))
            return ContentDialogResult.None;
        object? OwnerPage() => (object?)child?.Page ?? shell.CurrentPage;
        var page = OwnerPage();
        bool StillCurrent() => generation == _privacyGeneration && (child?.AcceptsNavigation ?? shell.CanPresentDialog(allowOnLockPage)) &&
            ReferenceEquals(page, OwnerPage()) && canShowAfterClosing?.Invoke() != false;
        while (Active.FirstOrDefault(p => !p.Dismissed) is { } previous)
        {
            // A closing dialog can already be absent from the visual tree while WinUI
            // still owns its modal slot. Preserve a new, valid request during that gap.
            if (!StillCurrent()) return ContentDialogResult.None;
            if (!ReferenceEquals(previous.Dialog.XamlRoot, dialog.XamlRoot))
            {
                await previous.Released.Task;
                continue;
            }
            if (!previous.Closing)
            {
                IndicateActiveDialog(previous.Dialog);
                return ContentDialogResult.None;
            }
            if (SmokeTest.BrowserAudit) SmokeTest.Report("modal transition: waiting for previous native dialog to finish closing");
            try { await previous.Released.Task.WaitAsync(TimeSpan.FromSeconds(6)); }
            catch (TimeoutException) { if (StillCurrent()) IndicateActiveDialog(previous.Dialog); return ContentDialogResult.None; }
        }
        if (!StillCurrent()) return ContentDialogResult.None;

        dialog.Style = (Style)Application.Current.Resources["WorkspaceDialogStyle"];
        // A non-null template creates title space even on custom, titleless sheets.
        if (dialog.Title is string { Length: > 0 } && dialog.TitleTemplate == null)
            dialog.TitleTemplate = (DataTemplate)Application.Current.Resources["WorkspaceDialogTitle"];
        dialog.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("ms-appx:///Controls/PanelResources.xaml") });
        if (string.IsNullOrEmpty(dialog.PrimaryButtonText) && string.IsNullOrEmpty(dialog.SecondaryButtonText) &&
            string.IsNullOrEmpty(dialog.CloseButtonText))
            dialog.Resources["ContentDialogSeparatorThickness"] = new Thickness(0);

        var themeOwner = dialog.RequestedTheme == ElementTheme.Default ? dialog.XamlRoot?.Content as FrameworkElement : null;
        void SyncTheme(FrameworkElement owner, object _) => dialog.RequestedTheme = owner.ActualTheme;
        if (themeOwner != null)
        {
            dialog.RequestedTheme = themeOwner.ActualTheme;
            themeOwner.ActualThemeChanged += SyncTheme;
        }

        var presentation = new Presentation(dialog);
        void OnClosing(ContentDialog sender, ContentDialogClosingEventArgs args) => presentation.Closing = !args.Cancel;
        dialog.Closing += OnClosing;
        Active.Add(presentation);
        try
        {
            var result = await dialog.ShowAsync();
            return presentation.Dismissed ? ContentDialogResult.None : result;
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            AppLog.Warn("显示工作区对话框冲突，已忽略重复弹窗", ex);
            return ContentDialogResult.None;
        }
        finally
        {
            dialog.Closing -= OnClosing;
            if (themeOwner != null)
            {
                themeOwner.ActualThemeChanged -= SyncTheme;
                dialog.RequestedTheme = ElementTheme.Default;
            }
            Active.Remove(presentation);
            presentation.Released.TrySetResult();
            if (presentation.Dismissed)
            {
                dialog.Opacity = presentation.Opacity;
                dialog.IsHitTestVisible = presentation.WasHitTestVisible;
            }
        }
    }

    private static void IndicateActiveDialog(ContentDialog dialog)
    {
        if (!dialog.IsLoaded) return;
        if (dialog.FocusState == FocusState.Unfocused && dialog.XamlRoot != null &&
            Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(dialog.XamlRoot) == null)
            dialog.Focus(FocusState.Programmatic);
        FrameworkElementAutomationPeer.CreatePeerForElement(dialog)?.RaiseNotificationEvent(
            AutomationNotificationKind.ActionAborted, AutomationNotificationProcessing.MostRecent,
            "请先处理当前对话框。", "workspace-dialog");
    }

    internal static void DismissForPrivacy()
    {
        _privacyGeneration++;
        WorkspaceNativeDialogs.DismissForPrivacy(MainWindow.CurrentHandle);
        Dismiss(Active.ToArray());
    }

    internal static void CloseTransientPopups(XamlRoot? root)
    {
        if (root == null) return;
        try
        {
            foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
            {
                if (popup.Child is ToolTip tip) tip.IsOpen = false;
                else if (popup.IsLightDismissEnabled) popup.IsOpen = false;
            }
        }
        catch (Exception ex) { AppLog.Warn("关闭临时面板失败", ex); }
    }

    internal static void DismissRoot(XamlRoot? root)
    {
        if (root != null) Dismiss(Active.Where(p => ReferenceEquals(root, p.Dialog.XamlRoot)).ToArray());
    }

    private static void Dismiss(IEnumerable<Presentation> presentations)
    {
        foreach (var presentation in presentations)
        {
            presentation.Dismissed = true;
            var dialog = presentation.Dialog;
            try
            {
                UiMotion.Reset(dialog);
                dialog.Opacity = 0;
                dialog.IsHitTestVisible = false;
                dialog.Hide();
            }
            catch (Exception ex)
            {
                // The native popup can already be tearing down with the window.
                AppLog.Warn("关闭工作区对话框失败", ex);
            }
        }
    }
}
