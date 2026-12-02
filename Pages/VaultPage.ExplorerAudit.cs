using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Models;
using StealthWorkspace.Services;
using Windows.Graphics.Imaging;

namespace StealthWorkspace.Pages;

public sealed partial class VaultPage
{
    internal VaultViewState? ExplorerAuditReturnState { get; private set; }

    internal async Task CheckMediaExplorerAsync()
    {
        if (!SmokeTest.ExperienceTest || !AppPaths.HasDataRootOverride || !MediaVault.IsUnlocked ||
            MediaVault.VisibleItems.Count != 0) throw new InvalidOperationException("Folder audit requires an empty isolated vault.");
        static void Check(bool ok, string name)
        {
            SmokeTest.Report("folder audit: " + name + "=" + ok);
            if (!ok) throw new InvalidOperationException(name);
        }
        for (int i = 0; i < 80 && !_loaded; i++) await Task.Delay(40);
        void Toggle()
        {
            var peer = new ToggleButtonAutomationPeer(FolderViewToggle);
            ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)).Toggle();
        }
        Toggle();
        await Task.Delay(100);
        Check(InExplorer && ExplorerPanel.IsLoaded && ExplorerPanel.Visibility == Visibility.Visible && SettingsService.Instance.Data.MediaFolderView,
            "native toggle switches the layout and records preference");
        string fixture = Path.Combine(Path.GetDirectoryName(SmokeTest.OutputPath!)!, "folder-fixture");
        Directory.CreateDirectory(fixture);
        string image = Path.Combine(fixture, "湖边 – Landscape.png");
        await MediaAcceptance.CreateImageAsync(image, 240, 120, BitmapEncoder.PngEncoderId);
        string tall = Path.Combine(fixture, "纵向.png");
        await MediaAcceptance.CreateImageAsync(tall, 80, 240, BitmapEncoder.PngEncoderId);
        async Task<string> CreateInUi(string name)
        {
            static T? Find<T>(DependencyObject? node, Func<T,bool> match) where T : FrameworkElement
            {
                if (node == null) return null;
                if (node is T part && match(part)) return part;
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    if (Find(VisualTreeHelper.GetChild(node, i), match) is { } found) return found;
                return null;
            }
            T? DialogPart<T>(Func<T,bool> match) where T : FrameworkElement => VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot)
                .Select(p => Find(p.Child, match)).FirstOrDefault(x => x != null);
            MediaAcceptance.Invoke(ExplorerCreate);
            TextBox? input = null;
            for (int i = 0; i < 120 && (input = DialogPart<TextBox>(box => Equals(box.Header, "文件夹名称"))) == null; i++) await Task.Delay(40);
            if (input == null) throw new InvalidOperationException("Folder name dialog missing.");
            input.Text = name;
            Button? primary = null;
            for (int i = 0; i < 120 && (primary = DialogPart<Button>(button => button.Name == "PrimaryButton" && button.IsEnabled)) == null; i++)
                await Task.Delay(40);
            if (primary == null) throw new InvalidOperationException("Folder save button missing.");
            MediaAcceptance.Invoke(primary);
            for (int i = 0; i < 120 && !_entries.Any(e => e.Name == name); i++) await Task.Delay(40);
            return _entries.Single(e => e.Name == name).Id;
        }
        string outer = await CreateInUi("旅行");
        OpenExplorerEntry(_entries.Single());
        string nested = await CreateInUi("照片");
        Check(_folderId == outer && _entries.Single().Id == nested, "navigate nested folders");
        OpenExplorerEntry(_entries.Single());
        var imported = await ImportFilesAsync([image, tall]);
        Check(imported == (2,0) && _entries.Count == 2 && _entries.All(e => e.File?.MediaFolderId == nested), "imports land in displayed folder");
        for (int i = 0; i < 150 && _thumbnailImages.Count(img => img.Source != null) < 2; i++) await Task.Delay(40);
        Check(_thumbnailImages.Count(img => img.Source != null && img.Stretch == Microsoft.UI.Xaml.Media.Stretch.Uniform) == 2,
            "landscape and portrait thumbnails rendered without cropping");
        await UiCapture.SaveAsync(this, "folder-thumbnails.png");
        OpenExplorerEntry(null);
        MediaAcceptance.Invoke(ExplorerUp);
        await Task.Delay(80);
        Check(_folderId == outer && ((MediaEntry?)ExplorerGrid.SelectedItem)?.Id == nested, "up restores child selection");
        Explore("");
        var paths = new List<string>();
        for (int i = 0; i < 144; i++)
        {
            string path = Path.Combine(fixture, $"示例-{i:D3}.png");
            File.Copy(i % 2 == 0 ? image : tall, path);
            paths.Add(path);
        }
        var watch = Stopwatch.StartNew();
        var batch = await ImportFilesAsync(paths);
        Check(batch == (144,0) && _entries.Count == 145, "large mixed file and folder view");
        SmokeTest.Report($"folder audit: 144 local PNG imports and catalog commit took {watch.ElapsedMilliseconds} ms");
        await Task.Delay(500);
        int realized = Enumerable.Range(0, _entries.Count).Count(i => ExplorerGrid.ContainerFromIndex(i) != null);
        Check(realized > 0 && realized < _entries.Count, "offscreen thumbnail cards remain virtualized");
        SmokeTest.Report($"folder audit: {realized} of {_entries.Count} cards realized");
        if (ExplorerGrid.ContainerFromIndex(0) is not GridViewItem { ContentTemplateRoot: FrameworkElement tile } ||
            tile.FindName("DirectoryIcon") is not FontIcon glyph) throw new InvalidOperationException("Folder icon container missing.");
        byte[] icon = await UiCapture.PixelsAsync(glyph);
        Check(glyph.Visibility == Visibility.Visible && icon.Where((_, index) => (index & 3) == 3).Count(alpha => alpha > 120) > 30,
            "folder tile retains a visible icon after thumbnail recycling");
        await UiCapture.SaveAsync(this, "folder-mixed.png");
        SearchBox.Text = "示例-12";
        for (int i = 0; i < 60 && _entries.Count != 10; i++) await Task.Delay(40);
        Check(_entries.Count == 10, "search file names within folder");
        SearchBox.Text = "";
        for (int i = 0; i < 60 && _entries.Count != 145; i++) await Task.Delay(40);
        Toggle();
        await Task.Delay(100);
        Check(!InExplorer && _displayedItems.Count == 146 && MediaVault.VisibleItems.Count == 146, "gallery still shows same physical media");
        Toggle();
        Explore(nested);
        SelectExplorerEntry(_entries[0].Id);
        ExplorerAuditReturnState = CaptureViewState();
        OpenExplorerEntry(ExplorerGrid.SelectedItem as MediaEntry);
    }
}
