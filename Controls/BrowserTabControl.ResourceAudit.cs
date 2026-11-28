using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Models;
using StealthWorkspace.Pages;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    internal async Task CheckVideoPerformanceAsync()
    {
        if (!SmokeTest.UiSmoke || !AppPaths.HasDataRootOverride || !VaultService.Instance.IsUnlocked)
            throw new InvalidOperationException("Video performance audit requires isolated test data.");
        await using var fixture = new BrowserHttpFixture();
        byte[] clip = await fixture.ResourceBodyAsync("canvas.webm");
        const int padding = 8 * 1024 * 1024;
        byte[] body = new byte[clip.Length + 5 + padding];
        clip.CopyTo(body, 0);
        // Append an EBML Void with an explicit four-byte size to the tiny playable sample.
        body[clip.Length] = 0xec;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(clip.Length + 1), 0x10000000 | padding);
        new Random(137).NextBytes(body.AsSpan(clip.Length + 5));
        fixture.VideoBenchmarkBody = body;
        await NavigateAuditAsync(fixture.Address + BrowserHttpFixture.ResourcePath + "gallery");
        await EvaluateAuditAsync("""
            (() => { const player = document.createElement('video'); player.preload = 'none';
                player.src = 'benchmark.webm'; document.body.append(player); })()
            """);
        var selected = AuditResource(await DiscoverPageResourcesAsync(), "benchmark.webm");
        using var process = Process.GetCurrentProcess();
        for (int run = 0; run <= 5; run++)
        {
            long peakRss = 0;
            long allocated = GC.GetTotalAllocatedBytes(true);
            var watch = Stopwatch.StartNew();
            var job = QueuePageResources([selected]).Single();
            while (job.IsPending && watch.Elapsed < TimeSpan.FromSeconds(60))
            {
                process.Refresh();
                peakRss = Math.Max(peakRss, process.WorkingSet64);
                await Task.Delay(15);
            }
            watch.Stop();
            allocated = GC.GetTotalAllocatedBytes(true) - allocated;
            await AwaitResourceJobsAsync([job]);
            var verified = await VerifyResourceItemAsync(body, SettingsService.Instance.Data.RememberDownloadSite ? "127.0.0.1" : null);
            SmokeTest.Report($"video-benchmark run={run} bytes={body.Length} elapsedMs={watch.ElapsedMilliseconds} allocatedBytes={allocated} peakRss={peakRss} sha256={verified.ContentSha256}");
            await VaultService.Instance.DeleteItemAsync(verified);
        }
    }

    internal async Task CheckVideoDownloadAsync()
    {
        if (!SmokeTest.UiSmoke || !AppPaths.HasDataRootOverride || !VaultService.Instance.IsUnlocked)
            throw new InvalidOperationException("Video audit requires an isolated unlocked workspace.");
        await using var fixture = new BrowserHttpFixture();
        await NavigateAuditAsync(fixture.Address + BrowserHttpFixture.ResourcePath + "gallery");
        await EvaluateAuditAsync("""
            (() => { const v = document.createElement('video'); v.id = 'video-test'; v.preload = 'none';
                v.src = 'canvas.webm'; document.body.append(v); })()
            """);
        MediaAcceptance.Invoke(BrowserMenuBtn);
        await WaitForResourceAuditAsync(() => MoreActionsFlyout.IsOpen && PageVideosBtn?.IsLoaded == true, "video action available");
        MediaAcceptance.Invoke(PageVideosBtn!);
        await WaitForResourceAuditAsync(() => _resourcePane?.FindName("ResourceGrid") is GridView { Items.Count: 1 } &&
            _resourcePane.FindName("TypeFilter") is ComboBox { SelectedIndex: 2 }, "video-only picker");
        var pane = _resourcePane!;
        var grid = (GridView)pane.FindName("ResourceGrid");
        var row = (BrowserResourceTile)grid.Items[0];
        ResourceCheck(row.Name == "canvas.webm" && row.Resource.PlayerId > 0, "only the downloadable player is listed");
        MediaAcceptance.Invoke((Button)pane.FindName("SelectVisibleButton"));
        var save = (Button)pane.FindName("SaveButton");
        await WaitForResourceAuditAsync(() => save.IsEnabled, "selected video can be saved");
        MediaAcceptance.Invoke(save);
        await WaitForResourceAuditAsync(() => BrowserDownloads.Items.Any(download => download.FileName == "canvas.webm" && !download.IsPending),
            "single video download result");
        var item = await VerifyResourceItemAsync(await fixture.ResourceBodyAsync("canvas.webm"),
            SettingsService.Instance.Data.RememberDownloadSite ? "127.0.0.1" : null);
        ResourceCheck(item.MediaType == "Video" && item.OriginalFileName == "canvas.webm",
            "toolbar video action saved the exact playable WebM into the encrypted library");
        CloseResourcePane();
    }

    internal async Task CheckResourceCollectionAsync()
    {
        var vault = VaultService.Instance;
        if (!SmokeTest.UiSmoke || !AppPaths.HasDataRootOverride || !vault.IsUnlocked)
            throw new InvalidOperationException("Resource collection audit requires an unlocked, isolated UI fixture.");
        await using var fixture = new BrowserHttpFixture();
        var existing = vault.VisibleItems.Select(item => item.Id).ToHashSet();
        var settings = SettingsService.Instance.Data;
        bool remember = settings.RememberDownloadSite;
        Frame? libraryFrame = null;
        try
        {
            settings.RememberDownloadSite = true;
            string gallery = fixture.Address + BrowserHttpFixture.ResourcePath + "gallery";
            await NavigateAuditAsync(gallery);
            await WaitForResourceAuditAsync(() => CanPickPageResources, "active document");
            var snapshot = await DiscoverPageResourcesAsync();
            var alpine = AuditResource(snapshot, "alpine-original.svg");
            ResourceCheck(!snapshot.Truncated && alpine.HasOriginalCandidate &&
                alpine.Width == 480 && alpine.ThumbnailBytes is { Length: > 0 } &&
                snapshot.Items.Any(i => i.Addresses.Any(a => a.EndsWith("/courtyard.svg"))) &&
                !snapshot.Items.Any(i => i.Key.Contains("opt-out.mp4", StringComparison.Ordinal)),
                "discovers displayed dimensions, a bounded preview and CSS imagery, respects media opt-out");
            ResourceCheck(fixture.CountRequests(BrowserHttpFixture.ResourceWikiPath) == 0 &&
                new[] { "alpine-original.svg", "denied-original.svg", "wiki-original.svg", "journal.txt", "retry.txt", "cross.txt" }
                    .All(name => fixture.CountRequests(BrowserHttpFixture.ResourcePath + name) == 0),
                "opening discovery does not request originals or linked files");
            ResourceCheck(await EvaluateAuditAsync("!document.cookie.includes('resource_audit_session')") == "true",
                "fixture credential is HttpOnly");
            var confirmed = await CheckPickerSelectionAsync(fixture);
            ResourceCheck(confirmed.Count == 2 && confirmed.Any(item => item.Key == alpine.Key), "picker returned both visible and filtered selections");
            alpine = confirmed.Single(item => item.Key == alpine.Key);

            const string inlineSvg = "<svg xmlns='http://www.w3.org/2000/svg' width='260' height='140'><rect width='260' height='140' fill='#3e746c'/></svg>";
            await EvaluateAuditAsync($$"""
                (() => {
                    document.getElementById('next').click();
                    const svg = {{JsonSerializer.Serialize(inlineSvg)}};
                    const urls = ['data:image/svg+xml,' + encodeURIComponent(svg),
                        URL.createObjectURL(new Blob([svg], { type: 'image/svg+xml' }))];
                    for (const url of urls) {
                        const image = new Image(); image.className = 'added-resource'; image.alt = '内嵌插画';
                        image.src = url; document.body.appendChild(image);
                    }
                    const canvas = document.createElement('canvas'); canvas.width = 96; canvas.height = 48;
                    const ctx = canvas.getContext('2d'); ctx.fillStyle = '#b26846'; ctx.fillRect(0, 0, 96, 48);
                    const webp = new Image(); webp.className = 'added-resource'; webp.id = 'webp-study';
                    webp.alt = 'WebP 色样'; webp.src = canvas.toDataURL('image/webp'); document.body.appendChild(webp);
                })()
                """);
            for (int i = 0; i < 100 && await EvaluateAuditAsync("Array.from(document.querySelectorAll('.added-resource')).filter(i=>i.complete&&i.naturalWidth).length===3") != "true"; i++)
                await Task.Delay(30);
            string webpData = JsonSerializer.Deserialize<string>(await EvaluateAuditAsync("document.getElementById('webp-study').src.split(',')[1]"))!;
            var updated = await DiscoverPageResourcesAsync();
            var inline = updated.Items.Single(i => i.Key.StartsWith("inline-image:", StringComparison.Ordinal) && i.Width == 260);
            var webp = updated.Items.Single(i => i.Key.StartsWith("inline-image:", StringComparison.Ordinal) && i.Width == 96);
            var blob = updated.Items.Single(i => i.Key.StartsWith("blob:", StringComparison.Ordinal));
            var wiki = updated.Items.Single(i => i.Key == fixture.Address + BrowserHttpFixture.ResourceWikiPath);
            ResourceCheck(AuditResource(updated, "alpine-original.svg").Key == alpine.Key &&
                AuditResource(updated, "late.csv").Kind == BrowserResourceKind.Document,
                "refresh discovers dynamic links, data and blob images while preserving stable existing keys");
            await AwaitResourceJobsAsync(QueuePageResources([AuditResource(updated, "night.jpg")]));
            var batch = QueuePageResources([alpine, AuditResource(updated, "denied-original.svg"), AuditResource(updated, "dusk.png"),
                AuditResource(updated, "same-dusk.png"), AuditResource(updated, "night.jpg"), AuditResource(updated, "journal.txt"), inline, blob,
                AuditResource(updated, "dot.gif"), webp, wiki, AuditResource(updated, "batch-retry.txt")]);
            var receipt = BrowserDownloads.Batches[0];
            await WaitForResourceAuditAsync(() => receipt.PendingCount == 0, "initial batch receipt");
            ResourceCheck(batch.Count == 12 && receipt.TotalCount == 12 && receipt.NewCount == 8 && receipt.ExistingCount == 3 &&
                receipt.FailedCount == 1 && receipt.RetryableCount == 1 && receipt.CancelledCount == 0 && receipt.SavedIds.Count == 9,
                "one batch accounts for 12 choices: 8 newly encrypted, 3 already present, 1 failed");
            await WaitForResourceAuditAsync(() => ToastRetryBatch.Visibility == Visibility.Visible && DownloadToastDesc.Text == receipt.Summary, "display actual batch results in the browsing window");
            MediaAcceptance.Invoke(ToastRetryBatch);
            await WaitForResourceAuditAsync(() => receipt.PendingCount == 1 || receipt.FailedCount == 0, "retry from the receipt action");
            ResourceCheck(receipt.RetryFailed() == 0, "the visible retry action schedules only the eligible failure, even when invoked twice");
            await AwaitResourceJobsAsync(batch);
            ResourceCheck(receipt.NewCount == 9 && receipt.ExistingCount == 3 && receipt.FailedCount == 0 &&
                fixture.CountRequests(BrowserHttpFixture.ResourcePath + "batch-retry.txt") == 2,
                "retry updates the original receipt and preserves all previously completed members");
            ResourceCheck(batch[1].Status.Contains("显示版本") && batch[3].Status.Contains("相同内容") &&
                batch[7].Status.Contains("相同内容"),
                "failed original is labeled with fallback, duplicate URLs and encodings reuse authenticated content");
            var png = await VerifyResourceItemAsync(await fixture.ResourceBodyAsync("dusk.png"), "127.0.0.1");
            foreach (string name in new[] { "alpine-original.svg", "harbor-preview.svg", "night.jpg", "journal.txt", "dot.gif", "wiki-original.svg" })
                await VerifyResourceItemAsync(await fixture.ResourceBodyAsync(name), "127.0.0.1");
            await VerifyResourceItemAsync(Encoding.UTF8.GetBytes(inlineSvg), "127.0.0.1");
            await VerifyResourceItemAsync(Convert.FromBase64String(webpData), "127.0.0.1");
            ResourceCheck(fixture.CountRequests(BrowserHttpFixture.ResourcePath + "alpine-original.svg") == 1 &&
                fixture.CountRequests(BrowserHttpFixture.ResourcePath + "denied-original.svg") == 1,
                "the authenticated original and fallback were each requested only when selected");
            ResourceCheck(fixture.CountRequests(BrowserHttpFixture.ResourceWikiPath) == 1 &&
                fixture.CountRequests(BrowserHttpFixture.ResourcePath + "wiki-original.svg") == 1 &&
                fixture.CountRequests(BrowserHttpFixture.ResourcePath + "other-photo.jpg") == 0 && !batch[10].Status.Contains("显示版本"),
                "one selected Wikimedia-style file description resolves only its declared full image");
            var preview = await VaultImageDecoder.DecodeAsync(png, 512, CancellationToken.None);
            using (preview.Source) ResourceCheck(preview.Width == 352 && preview.Height == 224,
                "library image decoder opens encrypted PNG at original dimensions");
            await EvaluateAuditAsync("(()=>{const a=document.createElement('a');a.href='shore.wav';a.textContent='海岸录音';document.body.append(a)})()");
            var wave = AuditResource(await DiscoverPageResourcesAsync(), "shore.wav");
            ResourceCheck(wave.Kind == BrowserResourceKind.Audio && fixture.CountRequests(BrowserHttpFixture.ResourcePath + "shore.wav") == 0,
                "direct WAV is discovered without requesting its body");
            var audioJobs = QueuePageResources([wave]);
            await AwaitResourceJobsAsync(audioJobs);
            var audio = await VerifyResourceItemAsync(await fixture.ResourceBodyAsync("shore.wav"), "127.0.0.1");
            ResourceCheck(audio.MediaType == "Audio" && audio.OriginalFileName == "shore.wav",
                "generic binary PCM WAVE retains its audio classification, name and original samples");
            var observedAudio = ResourceValue(await ResourceProtocolAsync(_hookedCore!, "Runtime.evaluate", new
            {
                expression = """
                    (async () => {
                        const url = new URL('sound-sample', document.baseURI).href;
                        const response = await fetch(url);
                        await response.arrayBuffer();
                        for (let i = 0; i < 100; i++) {
                            const entry = performance.getEntriesByName(url, 'resource').at(-1);
                            if (entry) return [entry.initiatorType, entry.responseStatus, entry.contentType].join(' ');
                            await new Promise(resolve => setTimeout(resolve, 20));
                        }
                        return 'no completed timing entry';
                    })()
                    """,
                awaitPromise = true, returnByValue = true
            }, ResourceDocumentToken));
            ResourceCheck(observedAudio.GetString() == "fetch 200 audio/wav",
                $"page completed its own extensionless audio request ({observedAudio.GetString()})");
            var responseOnly = AuditResource(await DiscoverPageResourcesAsync(), "sound-sample");
            ResourceCheck(responseOnly.Kind == BrowserResourceKind.Audio && fixture.CountRequests(BrowserHttpFixture.ResourcePath + "sound-sample") == 1,
                "an extensionless WAV with no media element is discovered from its observed response without a probe");
            var networkAudio = QueuePageResources([responseOnly]);
            await AwaitResourceJobsAsync(networkAudio);
            ResourceCheck(networkAudio[0].Status.Contains("相同内容"), "response-only audio can be saved and resolves to the same authenticated vault bytes");

            await EvaluateAuditAsync("""
                (() => {
                    const player = document.createElement('audio');
                    player.preload = 'none';
                    player.src = 'sound-sample';
                    player.setAttribute('controlslist', 'nodownload');
                    document.body.append(player);
                })()
                """);
            int previousAudioRequests = fixture.CountRequests(BrowserHttpFixture.ResourcePath + "sound-sample");
            var restricted = QueuePageResources([responseOnly]).Single();
            await WaitForResourceAuditAsync(() => !restricted.IsPending, "respect a newly restricted selection");
            ResourceCheck(restricted.Outcome == CollectionOutcome.Failed && !restricted.CanRetryVault &&
                fixture.CountRequests(BrowserHttpFixture.ResourcePath + "sound-sample") == previousAudioRequests,
                "a site opt-out after selection stops the audio before another request and disables retry");

            int stored = vault.VisibleItems.Count;
            var rejected = QueuePageResources([AuditResource(updated, "cross.txt"), AuditResource(updated, "disguised.pdf"), AuditResource(updated, "retry.txt")]);
            ResourceCheck(rejected.Count == 3, "permission, response-type and retry tests queued");
            await WaitForResourceAuditAsync(() => rejected.All(item => !item.IsPending), "failed downloads");
            ResourceCheck(rejected.All(item => item.CanRetryVault && !item.IsCompleted &&
                !item.Status.Contains(fixture.Address, StringComparison.Ordinal)) && vault.VisibleItems.Count == stored &&
                fixture.CountRequests(BrowserHttpFixture.ResourcePath + "cross.txt") > 0 && !fixture.CrossOriginCookieSent,
                "CORS denial, HTML sign-in response and HTTP 503 leave no entry or address in task status");
            int failedHistoryCount = BrowserDownloads.Items.Count;
            var reselected = QueuePageResources([AuditResource(updated, "retry.txt")]);
            ResourceCheck(reselected.Count == 0 && BrowserDownloads.Items.Count == failedHistoryCount && rejected[2].IsPending,
                "selecting a failed resource retries its existing task");
            await AwaitResourceJobsAsync([rejected[2]]);
            await VerifyResourceItemAsync(await fixture.ResourceBodyAsync("retry.txt"), "127.0.0.1");
            ResourceCheck(fixture.CountRequests(BrowserHttpFixture.ResourcePath + "retry.txt") == 2, "retry opens a fresh successful request");

            settings.RememberDownloadSite = false;
            var privateNote = QueuePageResources([AuditResource(updated, "late.csv")]);
            ResourceCheck(privateNote.Count == 1, "source preference fixture queued");
            await AwaitResourceJobsAsync(privateNote);
            await VerifyResourceItemAsync(await fixture.ResourceBodyAsync("late.csv"), null);
            settings.RememberDownloadSite = true;
            await CheckResourceCancellationAsync(fixture, updated);
            await EvaluateAuditAsync("fetch('session-check.txt').then(r=>document.body.dataset.sessionCheck=r.ok?'ok':'failed')");
            for (int i = 0; i < 100 && await EvaluateAuditAsync("document.body.dataset.sessionCheck==='ok'") != "true"; i++)
                await Task.Delay(35);
            ResourceCheck(await EvaluateAuditAsync("document.body.dataset.sessionCheck==='ok'") == "true",
                "normal page requests remain signed in after failed, retried and cancelled transfers");
            await CheckResourceVolumeAsync(fixture);

            // Exercise the actual completed-task command and check the selected library tile.
            // A large finished history may have already trimmed the first PNG task.
            await NavigateAuditAsync(gallery);
            await WaitForResourceAuditAsync(() => CanPickPageResources, "return to gallery");
            var finalPage = await DiscoverPageResourcesAsync();
            var finalGroup = QueuePageResources([AuditResource(finalPage, "dusk.png"), AuditResource(finalPage, "same-dusk.png"),
                AuditResource(finalPage, "journal.txt")]);
            var recentBatch = BrowserDownloads.Batches[0];
            await AwaitResourceJobsAsync(finalGroup);
            var recent = finalGroup[0];
            ResourceCheck(BrowserDownloads.Items.Contains(recent), "completed PNG remains accessible in the current task list");
            libraryFrame = ((FrameworkElement)XamlRoot.Content).FindName("NavFrame") as Frame ??
                throw new InvalidOperationException("Could not find the workspace frame.");
            recent.ShowVaultItem();
            await WaitForResourceAuditAsync(() => libraryFrame.Content is VaultPage page && page.CaptureViewState().SelectedId == png.Id,
                "open saved task in library");
            var galleryPage = (VaultPage)libraryFrame.Content;
            ResourceCheck(await galleryPage.WaitForSmokeThumbnailAsync(png.Id),
                "completed task opens its selected encrypted item with a decoded library thumbnail");
            ResourceCheck(recentBatch.OpenInVault(), "open the whole batch in the encrypted media library");
            await WaitForResourceAuditAsync(() => libraryFrame.Content is VaultPage filtered &&
                filtered.CaptureViewState().BatchId == recentBatch.Id && filtered.DisplayedItems.Count() == 2, "show only the two distinct files in this batch");
            galleryPage = (VaultPage)libraryFrame.Content;
            ResourceCheck(galleryPage.DisplayedItems.Select(i => i.Id).ToHashSet().SetEquals(recentBatch.SavedIds),
                "batch view shows precisely its stored IDs, including a preexisting duplicate");
            const string collectionName = "湖岸选片";
            var savedIds = recentBatch.SavedIds.ToHashSet();
            var namingButton = (Button)galleryPage.FindName("SaveCollectionButton");
            MediaAcceptance.Invoke(namingButton);
            TextBox? nameField = null;
            await WaitForResourceAuditAsync(() => (nameField = VisualTreeHelper.GetOpenPopupsForXamlRoot(galleryPage.XamlRoot)
                .Select(p => FindEdgeAuditVisual<TextBox>(p.Child, t => Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(t) == "CollectionNameInput"))
                .FirstOrDefault(t => t != null)) != null, "open the collection name field");
            nameField!.Text = collectionName;
            Button? saveName = null;
            await WaitForResourceAuditAsync(() => (saveName = VisualTreeHelper.GetOpenPopupsForXamlRoot(galleryPage.XamlRoot)
                .Select(p => FindFixtureButton(p.Child, "PrimaryButton")).FirstOrDefault(b => b != null)) != null, "enable named collection save");
            MediaAcceptance.Invoke(saveName!);
            await WaitForResourceAuditAsync(() => galleryPage.CaptureViewState().CollectionName == collectionName, "switch from a batch to its saved collection");
            BrowserDownloads.ClearFinished();
            MainWindow.Current!.ReturnToVault(null);
            await WaitForResourceAuditAsync(() => libraryFrame.Content is VaultPage full && full.CaptureViewState().CollectionName == null &&
                full.FindName("CollectionSelector") is ComboBox { Items.Count: > 0 }, "reopen library after clearing download receipts");
            galleryPage = (VaultPage)libraryFrame.Content;
            ((ComboBox)galleryPage.FindName("CollectionSelector")).SelectedItem = collectionName;
            await WaitForResourceAuditAsync(() => galleryPage.CaptureViewState().CollectionName == collectionName, "open the collection from the library selector");
            ResourceCheck(!recentBatch.IsCurrent && galleryPage.DisplayedItems.Select(i => i.Id).ToHashSet().SetEquals(savedIds),
                "the named collection remains usable after clearing download history and reopening the library");
            await DeleteResourceFixturesFromGalleryAsync(galleryPage, existing);
        }
        finally
        {
            settings.RememberDownloadSite = remember;
            if (BrowserDownloads.QueuePaused) BrowserDownloads.ToggleQueuePause();
            BrowserDownloads.EndSession();
            if (VaultWork.Current is { } work) await work.Completion.WaitAsync(TimeSpan.FromSeconds(15));
            var created = vault.VisibleItems.Where(item => !existing.Contains(item.Id)).ToArray();
            if (created.Length != 0)
            {
                // Failure cleanup may run while thumbnail decoders are still reading fixture data.
                if (libraryFrame?.Content is VaultPage) libraryFrame.Navigate(typeof(BrowserPage));
                await WaitForResourceAuditAsync(() => created.All(FixtureReaderReleased), "release fixture preview handles");
                await vault.DeleteItemsAsync(created);
            }
        }
    }

    private async Task<IReadOnlyList<BrowserPageResource>> CheckPickerSelectionAsync(BrowserHttpFixture fixture)
    {
        MediaAcceptance.Invoke(ResourceButton);
        try
        {
            await WaitForResourceAuditAsync(() => _resourcePane?.FindName("ResourceGrid") is GridView { Items.Count: >= 4 } &&
                _resourcePane.FindName("RefreshButton") is Button { IsEnabled: true }, "open native collection pane");
            var picker = _resourcePane!;
            var grid = (GridView)picker.FindName("ResourceGrid");
            var search = (TextBox)picker.FindName("SearchField");
            var summary = (TextBlock)picker.FindName("SelectionSummary");
            var rows = grid.Items.OfType<BrowserResourceTile>().Take(4).ToArray();
            ResourceCheck(WebContentArea.ActualWidth > 100 && WebContentArea.ActualHeight > 80 &&
                ResourcePaneHost.Visibility == Visibility.Visible && ResourcePaneHost.Child == picker,
                "page and collection pane both retain a usable viewport");
            await CheckPickerToolsAsync(picker, grid, fixture);
            async Task MarkAsync(BrowserResourceTile tile, bool add)
            {
                var target = grid.Items.OfType<BrowserResourceTile>().Single(t => t.Resource.Key == tile.Resource.Key);
                grid.ScrollIntoView(target);
                // UIA exposes GridView data-item peers. The recyclable visual wrapper can outlive its previous row.
                var gridPeer = FrameworkElementAutomationPeer.CreatePeerForElement(grid);
                ISelectionItemProvider? provider = null;
                await WaitForResourceAuditAsync(() =>
                {
                    if (grid.ContainerFromItem(target) is not GridViewItem container || !ReferenceEquals(container.Content, target) ||
                        grid.IndexFromContainer(container) != grid.Items.IndexOf(target)) return false;
                    provider = gridPeer?.GetChildren()?.OfType<ItemAutomationPeer>().FirstOrDefault(p =>
                        ReferenceEquals(p.Item, target) && p.GetName() == target.AccessibleName)?.GetPattern(PatternInterface.SelectionItem) as ISelectionItemProvider;
                    if (provider != null) return true;
                    var owner = FrameworkElementAutomationPeer.CreatePeerForElement(container);
                    var peer = owner?.EventsSource ?? owner;
                    if (peer?.GetName() == target.AccessibleName)
                        provider = peer.GetPattern(PatternInterface.SelectionItem) as ISelectionItemProvider;
                    return provider != null;
                }, $"realize the native selection provider for {target.Name}");
                if (add) provider!.AddToSelection();
                else provider!.RemoveFromSelection();
            }
            async Task CheckAsync(int total, params BrowserResourceTile[] visible)
            {
                var expected = visible.Select(tile => tile.Resource.Key).ToHashSet();
                HashSet<string> ActualSelection() => grid.SelectedRanges.SelectMany(range => Enumerable.Range(range.FirstIndex, (int)range.Length))
                    .Select(index => ((BrowserResourceTile)grid.Items[index]).Resource.Key).ToHashSet();
                try
                {
                    await WaitForResourceAuditAsync(() => ActualSelection().SetEquals(expected) && summary.Text.Contains($"已选 {total} 项", StringComparison.Ordinal),
                        $"native selection and picker count {total}/{visible.Length}");
                }
                catch (TimeoutException)
                {
                    SmokeTest.Report($"fixture picker: {summary.Text}; expected={string.Join(',', visible.Select(t => t.Name))}; " +
                        $"actual={string.Join(',', grid.Items.OfType<BrowserResourceTile>().Where(t => ActualSelection().Contains(t.Resource.Key)).Select(t => t.Name))}");
                    throw;
                }
            }
            await MarkAsync(rows[0], true); await CheckAsync(1, rows[0]);
            await MarkAsync(rows[1], true); await CheckAsync(2, rows[0], rows[1]);
            await EvaluateAuditAsync("(()=>{document.getElementById('next').click();window.scrollTo(0,document.body.scrollHeight);return true})()");
            await WaitForResourceAuditAsync(() => grid.Items.OfType<BrowserResourceTile>().Any(t => t.Name == "late.csv"), "page interaction adds new resource without closing or refreshing pane");
            await CheckAsync(2, rows[0], rows[1]);
            await EvaluateAuditAsync("(()=>{const a=document.createElement('a');a.id='virtual-note';a.href='virtual-note.txt';a.textContent='驻留测试';document.body.append(a)})()");
            search.Text = "virtual-note";
            await WaitForResourceAuditAsync(() => grid.Items.Count == 1, "virtual gallery adds an undownloaded document");
            var virtualNote = (BrowserResourceTile)grid.Items[0];
            await MarkAsync(virtualNote, true); await CheckAsync(3, virtualNote);
            await EvaluateAuditAsync("document.getElementById('virtual-note').remove()");
            await WaitForResourceAuditAsync(() => grid.Items.Count == 0 && summary.Text.Contains("已选 3 项"), "selection survives virtual list recycling");
            var onlySelected = (Microsoft.UI.Xaml.Controls.Primitives.ToggleButton)picker.FindName("OnlySelectedButton");
            var onlyPeer = FrameworkElementAutomationPeer.CreatePeerForElement(onlySelected);
            ((IToggleProvider)onlyPeer.GetPattern(PatternInterface.Toggle)).Toggle();
            await WaitForResourceAuditAsync(() => grid.Items.Count == 3, "review all selected items including one scrolled away");
            await MarkAsync(virtualNote, false);
            ((IToggleProvider)onlyPeer.GetPattern(PatternInterface.Toggle)).Toggle();
            search.Text = "";
            await CheckAsync(2, rows[0], rows[1]);
            await MarkAsync(rows[3], true); await CheckAsync(3, rows[0], rows[1], rows[3]);
            await MarkAsync(rows[1], false); await CheckAsync(2, rows[0], rows[3]);
            search.Text = rows[3].Name;
            await CheckAsync(2, rows[3]);
            var refresh = (Button)picker.FindName("RefreshButton");
            MediaAcceptance.Invoke(refresh);
            await WaitForResourceAuditAsync(() => refresh.IsEnabled && grid.Items.Count == 1, "refresh filtered selection");
            await CheckAsync(2, rows[3]);
            await MarkAsync(rows[3], false); await CheckAsync(1);
            search.Text = "";
            await CheckAsync(1, rows[0]);
            await MarkAsync(rows[3], true); await CheckAsync(2, rows[0], rows[3]);
            search.Text = rows[0].Name;
            await CheckAsync(2, rows[0]);
            var result = new[] { rows[0].Resource, rows[3].Resource };
            BrowserDownloads.ToggleQueuePause();
            MediaAcceptance.Invoke((Button)picker.FindName("SaveButton"));
            await WaitForResourceAuditAsync(() => BrowserDownloads.Batches.Count > 0 && BrowserDownloads.Batches[0].TotalCount == 2, "commit visible and filtered choices");
            var selected = BrowserDownloads.Batches[0];
            ResourceCheck(selected.Members.Select(item => item.FileName).ToHashSet().SetEquals(result.Select(item => item.DisplayName)) &&
                _resourcePane == picker && fixture.CountRequests(BrowserHttpFixture.ResourcePath + "alpine-original.svg") == 0,
                "native individual selection, refresh and hidden choices agree with the actual queue; pane stays open");
            foreach (var member in selected.Members) member.Cancel();
            ResourceCheck(selected.CancelledCount == 2 && selected.RetryFailed() == 0, "cancelled members remain distinct from retryable failures");
            return result;
        }
        finally
        {
            CloseResourcePane();
            if (BrowserDownloads.QueuePaused) BrowserDownloads.ToggleQueuePause();
        }
    }

    private static async Task CheckPickerToolsAsync(BrowserResourcePicker picker, GridView grid, BrowserHttpFixture fixture)
    {
        var tools = (Button)picker.FindName("FilterButton");
        MediaAcceptance.Invoke(tools);
        var flyout = (Flyout)tools.Flyout;
        await WaitForResourceAuditAsync(() => flyout.IsOpen, "open filter controls");
        var type = (ComboBox)picker.FindName("TypeFilter");
        var format = (ComboBox)picker.FindName("FormatFilter");
        var sort = (ComboBox)picker.FindName("SortFilter");
        var width = (NumberBox)picker.FindName("MinWidthBox");
        var height = (NumberBox)picker.FindName("MinHeightBox");
        type.SelectedIndex = 1;
        format.SelectedItem = format.Items.OfType<string>().Single(text => text.StartsWith("SVG", StringComparison.Ordinal));
        sort.SelectedIndex = 1;
        width.Value = 450;
        height.Value = 280;
        await WaitForResourceAuditAsync(() => grid.Items.Count > 0 && grid.Items.OfType<BrowserResourceTile>()
            .All(t => t.Format == "SVG" && t.Resource.Width >= 450 && t.Resource.Height >= 280), "apply simultaneous format and actual dimension filters");
        ResourceCheck(grid.Items.OfType<BrowserResourceTile>().Select(t => t.Area).SequenceEqual(
            grid.Items.OfType<BrowserResourceTile>().Select(t => t.Area).OrderDescending()), "sort filtered images by known area");
        width.Value = height.Value = 0;
        sort.SelectedIndex = format.SelectedIndex = type.SelectedIndex = 0;
        flyout.Hide();
        await WaitForResourceAuditAsync(() => !flyout.IsOpen && grid.Items.Count > 4, "restore the original page order");

        var target = grid.Items.OfType<BrowserResourceTile>().Single(t => t.Name == "alpine-original.svg");
        grid.ScrollIntoView(target);
        Button? preview = null;
        await WaitForResourceAuditAsync(() =>
        {
            if (grid.ContainerFromItem(target) is not GridViewItem card || !ReferenceEquals(card.Content, target)) return false;
            preview = FindFixtureButton(card, "PreviewButton");
            return preview?.IsLoaded == true && ReferenceEquals(preview.Tag, target);
        }, "realize the native preview button for the selected image");
        MediaAcceptance.Invoke(preview!);
        var displayed = (Image)picker.FindName("LargePreviewImage");
        await WaitForResourceAuditAsync(() => displayed.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 256 },
            "decode the page image at a larger preview size");
        ResourceCheck(target.Detail.Contains("页面") &&
            fixture.CountRequests(BrowserHttpFixture.ResourcePath + "alpine-original.svg") == 0,
            "preview identifies its displayed-page dimensions without requesting the linked original");
        MediaAcceptance.Invoke((Button)picker.FindName("PreviewBackButton"));
    }

    private static async Task DeleteResourceFixturesFromGalleryAsync(VaultPage page, HashSet<string> existing)
    {
        var vault = VaultService.Instance;
        var created = vault.VisibleItems.Where(item => !existing.Contains(item.Id)).ToArray();
        await WaitForResourceAuditAsync(() => !VaultWork.IsBusy, "release completed queue before deleting");
        // Use the same confirmation and preview-drain path as the library's batch delete button.
        Task deletion = page.DoDeleteAsync(created);
        Button? confirm = null;
        await WaitForResourceAuditAsync(() => (confirm = Microsoft.UI.Xaml.Media.VisualTreeHelper
            .GetOpenPopupsForXamlRoot(page.XamlRoot).Select(p => FindFixtureButton(p.Child, "PrimaryButton"))
            .FirstOrDefault(button => button is { IsEnabled: true })) != null || deletion.IsCompleted, "library batch delete confirmation");
        if (confirm == null) throw new InvalidOperationException("Library did not ask for batch delete confirmation.");
        MediaAcceptance.Invoke(confirm);
        await deletion.WaitAsync(TimeSpan.FromSeconds(45));
        ResourceCheck(existing.SetEquals(vault.VisibleItems.Select(item => item.Id)) &&
            created.All(item => !File.Exists(Path.Combine(AppPaths.MediaRoot, item.StoredFileName))),
            $"library batch deletion releases visible previews and removes all {created.Length} fixture items");
    }

    private static bool FixtureReaderReleased(VaultItem item)
    {
        try
        {
            using var handle = File.OpenHandle(Path.Combine(AppPaths.MediaRoot, item.StoredFileName),
                FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (IOException) { return false; }
    }

    private async Task CheckResourceCancellationAsync(BrowserHttpFixture fixture, BrowserResourceSnapshot snapshot)
    {
        int itemCount = VaultService.Instance.VisibleItems.Count;
        var before = Directory.GetFiles(AppPaths.MediaRoot).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var job = QueuePageResources([AuditResource(snapshot, "cancel.txt")]).Single();
        await WaitForResourceAuditAsync(() => fixture.SlowResourceBytesSent > 128 * 1024, "partial transfer before pause");
        job.TogglePauseResume();
        await WaitForResourceAuditAsync(() => job.Status.StartsWith("已暂停", StringComparison.Ordinal) && !VaultWork.IsBusy, "pause and close reader");
        ResourceCheck(before.SetEquals(Directory.GetFiles(AppPaths.MediaRoot)), "pausing releases the encrypted partial and keeps a resumable task");
        job.TogglePauseResume();
        await WaitForResourceAuditAsync(() => fixture.CountRequests(BrowserHttpFixture.ResourcePath + "cancel.txt") >= 2 &&
            fixture.SlowResourceBytesSent > CryptoService.DefaultChunkSize, "restarted chunked transfer");
        job.Cancel();
        await WaitForResourceAuditAsync(() => !job.IsPending && !VaultWork.IsBusy, "cancel stream and remove encrypted partial");
        ResourceCheck(!job.IsCompleted && !job.CanRetryVault && VaultService.Instance.VisibleItems.Count == itemCount &&
            before.SetEquals(Directory.GetFiles(AppPaths.MediaRoot)),
            "canceling an in-flight multi-chunk stream leaves no index entry or partial payload");
    }

    private async Task CheckResourceVolumeAsync(BrowserHttpFixture fixture)
    {
        await NavigateAuditAsync(fixture.Address + BrowserHttpFixture.ResourcePath + "preview-volume");
        await WaitForResourceAuditAsync(() => CanPickPageResources, "image preview gallery");
        var photos = await DiscoverPageResourcesAsync();
        var latePhoto = photos.Items[^1];
        int requests = fixture.CountRequests(BrowserHttpFixture.ResourcePath + "dusk.png");
        bool deferred = latePhoto.ThumbnailBytes == null;
        var latePreview = await latePhoto.GetThumbnailAsync(CancellationToken.None);
        ResourceCheck(photos.Items.Count == 56 && deferred && latePreview is { Length: > 0 and <= 49152 } &&
            requests == fixture.CountRequests(BrowserHttpFixture.ResourcePath + "dusk.png"),
            "photo beyond the initial thumbnails renders on demand without contacting the server");

        await NavigateAuditAsync(fixture.Address + BrowserHttpFixture.ResourcePath + "many");
        await WaitForResourceAuditAsync(() => CanPickPageResources, "large gallery");
        long start = Stopwatch.GetTimestamp();
        var first = await DiscoverPageResourcesAsync();
        var expanded = await DiscoverPageResourcesAsync(limit: 512);
        ResourceCheck(first.Truncated && first.Items.Count == 256 && !expanded.Truncated && expanded.Items.Count == 320 &&
            expanded.Items[^1].DisplayName == "note-319.txt" && fixture.CountRequests(BrowserHttpFixture.ResourcePath + "note-319.txt") == 0,
            $"larger scan reaches all 320 entries without eager fetches ({Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms for both scans)");
        var last = QueuePageResources(expanded.Items.TakeLast(6).ToArray());
        ResourceCheck(last.Count == 6, "last six results from the expanded page entered queue");
        await AwaitResourceJobsAsync(last);
        await VerifyResourceItemAsync(await fixture.ResourceBodyAsync("note-319.txt"), "127.0.0.1");

        BrowserDownloads.ToggleQueuePause();
        var waiting = QueuePageResources(first.Items);
        ResourceCheck(waiting.Count == 256 && waiting.All(job => job.IsQueued), "paused bulk queue retains 256 pending records");
        int pendingHistoryCount = BrowserDownloads.Items.Count;
        ResourceCheck(QueuePageResources(first.Items.Take(3).ToArray()).Count == 0 && BrowserDownloads.Items.Count == pendingHistoryCount,
            "selecting the same waiting resources keeps their original tasks");
        await EvaluateAuditAsync("history.replaceState(null, '', '?collection=next')");
        await WaitForResourceAuditAsync(() => waiting.All(job => !job.IsPending), "revoke same-document route");
        ResourceCheck(waiting.All(job => !job.IsCompleted && !job.CanRetryVault) &&
            fixture.CountRequests(BrowserHttpFixture.ResourcePath + "note-000.txt") == 0,
            "changing a single-page route revokes the old queue before any network request");
        var newRoute = await DiscoverPageResourcesAsync();
        var newWaiting = QueuePageResources([newRoute.Items[0]]).Single();
        await NavigateAuditAsync(fixture.Address + "/page");
        await WaitForResourceAuditAsync(() => !newWaiting.IsPending, "invalidate pending origin document");
        BrowserDownloads.ToggleQueuePause();
        ResourceCheck(!newWaiting.IsCompleted && !newWaiting.CanRetryVault &&
            fixture.CountRequests(BrowserHttpFixture.ResourcePath + "note-000.txt") == 0, "navigating revokes queued reads before network access");
        try
        {
            var stale = await OpenPageResourceAsync(first.Items[0], CancellationToken.None);
            await stale.Content.DisposeAsync();
            throw new InvalidOperationException("Previous document still authorized a read.");
        }
        catch (OperationCanceledException) { ResourceCheck(true, "even a retained selection cannot read across navigation"); }

        await NavigateAuditAsync(fixture.Address + BrowserHttpFixture.ResourcePath + "many");
        await WaitForResourceAuditAsync(() => CanPickPageResources, "return to large gallery");
        expanded = await DiscoverPageResourcesAsync(limit: 512);
        start = Stopwatch.GetTimestamp();
        var all = QueuePageResources(expanded.Items);
        ResourceCheck(all.Count == 320, "entire expanded page entered queue");
        await AwaitResourceJobsAsync(all, 150000);
        var elapsed = Stopwatch.GetElapsedTime(start);
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < 320; i++)
            hashes.Add(Convert.ToHexString(SHA256.HashData(await fixture.ResourceBodyAsync($"note-{i:D3}.txt"))));
        var matches = VaultService.Instance.VisibleItems.Where(item => item.ContentSha256 != null && hashes.Contains(item.ContentSha256)).ToArray();
        ResourceCheck(matches.Length == 320 && hashes.SetEquals(matches.Select(item => item.ContentSha256!)) &&
            matches.All(item => item.IsWebCollection && item.SourceHost == "127.0.0.1"),
            $"all 320 distinct payloads stored with correct encrypted catalog hashes in {elapsed.TotalSeconds:F2} s");
        foreach (int i in new[] { 0, 160, 319 }) await VerifyResourceItemAsync(await fixture.ResourceBodyAsync($"note-{i:D3}.txt"), "127.0.0.1");
        await WaitForResourceAuditAsync(() => BrowserDownloads.Items.Count <= 200, "trim finished session history");
        int retained = BrowserDownloads.Items.Count(job => all.Contains(job) && job.VaultVisibility == Visibility.Visible);
        ResourceCheck(retained is > 0 and <= 200, $"trimmed session history has {retained} completed links back to the library");
    }

    private static BrowserPageResource AuditResource(BrowserResourceSnapshot snapshot, string name) =>
        snapshot.Items.SingleOrDefault(item => item.Addresses.Any(a => Uri.TryCreate(a, UriKind.Absolute, out var uri) &&
            uri.AbsolutePath == BrowserHttpFixture.ResourcePath + name)) ??
            throw new InvalidOperationException("Missing resource fixture: " + name);

    private static async Task<VaultItem> VerifyResourceItemAsync(byte[] expected, string? expectedHost)
    {
        string digest = Convert.ToHexString(SHA256.HashData(expected));
        var vault = VaultService.Instance;
        var item = vault.VisibleItems.SingleOrDefault(i => i.ContentSha256 == digest) ??
            throw new InvalidOperationException("Could not find the expected unique content hash in the encrypted library.");
        using var decrypted = vault.OpenDecryptedStream(item);
        string actual = Convert.ToHexString(await SHA256.HashDataAsync(decrypted));
        var path = Path.Combine(AppPaths.MediaRoot, item.StoredFileName);
        var header = CryptoService.ReadHeader(path);
        byte[] encrypted = await File.ReadAllBytesAsync(path);
        ResourceCheck(actual == digest && item.IsWebCollection && item.SourceHost == expectedHost &&
            item.FileSizeBytes == expected.Length && header.PlainLength == expected.Length &&
            encrypted.AsSpan().IndexOf(expected.AsSpan(0, Math.Min(40, expected.Length))) < 0,
            $"decrypted {item.FileExtension} matches exact selected content, length and source preference");
        return item;
    }

    private static async Task AwaitResourceJobsAsync(IReadOnlyList<BrowserDownloadItem> jobs, int timeoutMs = 60000)
    {
        await WaitForResourceAuditAsync(() => jobs.All(job => !job.IsPending), "finish active queue", timeoutMs);
        foreach (var job in jobs)
            if (!job.IsCompleted || job.VaultVisibility != Visibility.Visible)
                throw new InvalidOperationException($"Resource job failed: {job.FileName} ({job.Status})");
    }

    private static async Task WaitForResourceAuditAsync(Func<bool> ready, string action, int timeoutMs = 20000)
    {
        long start = Environment.TickCount64;
        while (!ready())
        {
            if (Environment.TickCount64 - start >= timeoutMs) throw new TimeoutException("Resource audit timed out: " + action);
            await Task.Delay(35);
        }
    }

    private static void ResourceCheck(bool success, string detail)
    {
        SmokeTest.Report("resource collection: " + detail + "=" + success);
        if (!success) throw new InvalidOperationException(detail);
    }
}
