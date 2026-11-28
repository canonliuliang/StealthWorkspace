using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using StealthWorkspace.Models;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    internal async Task CheckSecureAttachmentsAsync()
    {
        await using var fixture = new BrowserHttpFixture();
        await NavigateAuditAsync(fixture.Address + "/page");
        var vault = VaultService.Instance;
        var settings = SettingsService.Instance.Data;
        if (!settings.EncryptBrowserDownloads) throw new InvalidOperationException("Audit requires private default");
        int before = vault.VisibleItems.Count;

        async Task<BrowserDownloadItem> DownloadAsync(string path)
        {
            var transfer = await BeginDownloadAuditAsync(fixture.Address + path);
            return BrowserDownloads.Items.First(i => i.FilePath == transfer.ResultFilePath);
        }
        static async Task UntilAsync(Func<bool> ready, Func<string>? detail = null)
        {
            for (int i = 0; i < 400 && !ready(); i++) await Task.Delay(50);
            if (!ready()) throw new TimeoutException("Private download did not reach expected state. " + detail?.Invoke());
        }

        var first = await DownloadAsync("/download?private-query=not-metadata");
        await UntilAsync(() => first.IsCompleted && !first.IsPending && first.VaultVisibility == Microsoft.UI.Xaml.Visibility.Visible);
        var saved = vault.VisibleItems.Single(i => i.OriginalFileName == first.FileName);
        using (var reader = new StreamReader(vault.OpenDecryptedStream(saved)))
            if (await reader.ReadToEndAsync() != "synthetic download check" || vault.VisibleItems.Count != before + 1 ||
                !first.UsesStaging || Directory.Exists(Path.GetDirectoryName(first.FilePath)) ||
                File.Exists(Path.Combine(BrowserDownloadFolders.Current, first.FileName)))
                throw new InvalidDataException("Secure attachment content or staging cleanup mismatch");
        SmokeTest.Report("attachments: native download imported and decrypted, no temporary file or download-folder copy");

        BrowserDownloads.ToggleQueuePause();
        var repeated = await DownloadAsync("/download?repeat");
        await UntilAsync(() => repeated.IsQueued);
        if (vault.VisibleItems.Count != before + 1 || !File.Exists(repeated.FilePath))
            throw new InvalidDataException("Paused queue did not hold received attachment");
        BrowserDownloads.ToggleQueuePause();
        await UntilAsync(() => repeated.IsCompleted && !repeated.IsPending);
        if (vault.VisibleItems.Count != before + 1 || !repeated.Status.Contains("相同内容") || File.Exists(repeated.FilePath))
            throw new InvalidDataException("Duplicate native attachment was retained");
        SmokeTest.Report("attachments: paused queue resumed and deduplicated a second attachment");

        var cancelled = await DownloadAsync("/download-slow");
        await UntilAsync(() => cancelled.Percent > 0);
        cancelled.Cancel();
        await UntilAsync(() => !cancelled.IsPending && !Directory.Exists(Path.GetDirectoryName(cancelled.FilePath)));
        if (cancelled.IsCompleted || vault.VisibleItems.Count != before + 1)
            throw new InvalidDataException("Cancelled native attachment was committed");
        SmokeTest.Report("attachments: cancellation removed partial download");

        string stale = Path.Combine(AppPaths.DataRoot, BrowserDownloadStaging.RootName, $"session-{int.MaxValue}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stale);
        await File.WriteAllTextAsync(Path.Combine(stale, "payload.bin.crdownload"), "synthetic incomplete download");
        await Task.Run(BrowserDownloadStaging.SweepStale);
        if (Directory.Exists(stale)) throw new IOException("Stale attachment was retained");
        SmokeTest.Report("attachments: startup sweep removed interrupted prior-process staging");

        await NavigateAuditAsync(fixture.Address + BrowserHttpFixture.ResourcePath + "gallery");
        async Task VerifyPageDownloadAsync(string gesture, string name, string expected)
        {
            var previous = BrowserDownloads.Items.ToHashSet();
            var core = _hookedCore!;
            string native = "no DownloadStarting event";
            string permission = "none", navigation = "none";
            bool multipleDownloadsRequested = false, permissionGranted = false;
            void OnPermission(CoreWebView2 sender, CoreWebView2PermissionRequestedEventArgs args)
            {
                permission = $"{args.PermissionKind} (userInitiated={args.IsUserInitiated}, state={args.State})";
                multipleDownloadsRequested = args.PermissionKind == CoreWebView2PermissionKind.MultipleAutomaticDownloads &&
                    Uri.TryCreate(args.Uri, UriKind.Absolute, out var site) && site.GetLeftPart(UriPartial.Authority) == fixture.Address;
                SmokeTest.Report($"attachments: {name} permission={permission}");
            }
            void OnNavigation(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
            {
                navigation = (Uri.TryCreate(args.Uri, UriKind.Absolute, out var url) ? url.Scheme : "?") + $" (cancel={args.Cancel})";
            }
            bool Received()
            {
                if (BrowserDownloads.Items.Any(item => !previous.Contains(item) && item.FileName == name)) return true;
                if (multipleDownloadsRequested && !permissionGranted)
                {
                    // Back-to-back page downloads can require the ordinary, scoped
                    // permission dialog. Drive its button only inside this fixture.
                    var confirm = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot)
                        .Select(p => ImageExperienceAcceptance.FindConfirm(p.Child, "允许本次请求")).FirstOrDefault(button => button != null);
                    if (confirm != null && Uri.TryCreate(core.Source, UriKind.Absolute, out var page) &&
                        page.GetLeftPart(UriPartial.Authority) == fixture.Address)
                    {
                        permissionGranted = true;
                        MediaAcceptance.Invoke(confirm);
                        SmokeTest.Report($"attachments: {name} one-time native download permission confirmed in fixture");
                    }
                }
                return false;
            }
            void Started(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs args)
            {
                var op = args.DownloadOperation;
                string scheme = Uri.TryCreate(op.Uri, UriKind.Absolute, out var url) ? url.Scheme : "?";
                native = $"{scheme}, {op.MimeType}, contentDisposition={op.ContentDisposition}, state={op.State}";
                SmokeTest.Report($"attachments: {name} native start ({native})");
            }
            string Snapshot() =>
                $"{name}, {fixture.PostExportObservation}, native={native}, permission={permission}, navigation={navigation}, records=" +
                string.Join(" | ", BrowserDownloads.Items.Where(item => !previous.Contains(item)).Select(item => item.FileName + "/" + item.Status));
            core.DownloadStarting += Started;
            core.PermissionRequested += OnPermission;
            core.NavigationStarting += OnNavigation;
            try
            {
                using var evaluated = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                    JsonSerializer.Serialize(new { expression = gesture, userGesture = true })));
                if (evaluated.RootElement.TryGetProperty("exceptionDetails", out _)) throw new InvalidOperationException(name + " gesture failed");
                SmokeTest.Report($"attachments: dispatched page gesture for {name}");
                await UntilAsync(Received, Snapshot);
            }
            finally { core.DownloadStarting -= Started; core.PermissionRequested -= OnPermission; core.NavigationStarting -= OnNavigation; }
            var record = BrowserDownloads.Items.Single(item => !previous.Contains(item) && item.FileName == name);
            await UntilAsync(() => record.IsCompleted && !record.IsPending && record.VaultVisibility == Microsoft.UI.Xaml.Visibility.Visible, Snapshot);
            var item = vault.VisibleItems.Single(entry => entry.OriginalFileName == name);
            byte[] expectedBytes = System.Text.Encoding.UTF8.GetBytes(expected);
            using var input = vault.OpenDecryptedStream(item);
            var actual = new byte[expectedBytes.Length];
            await input.ReadExactlyAsync(actual);
            if (!actual.AsSpan().SequenceEqual(expectedBytes) || input.ReadByte() != -1 || input.Length != expectedBytes.Length ||
                item.FileSizeBytes != expectedBytes.Length || item.SourceHost != "127.0.0.1" ||
                Directory.Exists(Path.GetDirectoryName(record.FilePath)))
                throw new InvalidDataException("Generated attachment content, source or cleanup mismatch");
            SmokeTest.Report($"attachments: {name} verified {actual.Length} exact bytes, source and released staging");
        }
        await VerifyPageDownloadAsync("""
            (() => { const form = document.createElement('form'); form.action = 'post-attachment';
                form.method = 'POST'; document.body.append(form); form.submit(); })()
            """, "account-export.txt", "export from signed-in form");
        await VerifyPageDownloadAsync("""
            (() => { const link = document.createElement('a');
                link.href = URL.createObjectURL(new Blob([], {type:'application/octet-stream'}));
                link.download = 'empty-export.bin'; document.body.append(link); link.click(); })()
            """, "empty-export.bin", "");
        SmokeTest.Report("attachments: authenticated form POST and a zero-byte browser-generated blob both imported with exact content and source");
    }
}
