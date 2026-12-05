using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    private const int MaxImageBytes = 32 * 1024 * 1024;
    private async void ReaderBindingCalled(CoreWebView2 sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs args)
    {
        if (_readerTicket == null || _imageSavePending || !IsForegroundTab || !IsLoaded || _hookedCore is not { } core ||
            !ReferenceEquals(sender, core)) return;
        try
        {
            using var message = JsonDocument.Parse(args.ParameterObjectAsJson);
            var data = message.RootElement;
            if (data.GetProperty("name").GetString() != SaveBinding ||
                data.GetProperty("executionContextId").GetInt32() != _readerContext) return;
            using var selection = JsonDocument.Parse(data.GetProperty("payload").GetString()!);
            var chosen = selection.RootElement;
            if (chosen.GetProperty("ticket").GetString() != _readerTicket) return;
            await SavePageImageAsync(chosen.GetProperty("url").GetString(), core.Source, _imageDocumentId,
                confirm: true, chosen.GetProperty("preview").GetString());
        }
        catch (Exception ex) { AppLog.Warn("Image reader selection", ex); }
    }

    private async Task SavePageImageAsync(string? source, string? document, ulong documentId, bool confirm, string? preview = null)
    {
        if (_imageSavePending || source == null || _hookedCore is not { } core) return;
        bool SameDocument() => !_isDisposed && IsLoaded && IsForegroundTab && VaultService.Instance.IsUnlocked &&
            core == _hookedCore && documentId == _imageDocumentId && core.Source == document;
        if (!SameDocument()) return;
        _imageSavePending = true;
        try
        {
            // A reader runs inside third-party page content. Only a native confirmation
            // authorizes its request. The native context-menu command is already trusted.
            if (confirm)
            {
                var content = new StackPanel { Spacing = 8 };
                if (preview is { Length: > 0 and <= 48000 })
                {
                    byte[] rawPreview = Convert.FromBase64String(preview);
                    var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                    bool decoded = false;
                    try
                    {
                        using var stream = new MemoryStream(rawPreview, writable: false);
                        await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
                        decoded = true;
                    }
                    catch
                    {
                        if (SkiaImageFallback.TryConvertBytesToPng(rawPreview, 512) is { } pngBytes)
                        {
                            using var pngStream = new MemoryStream(pngBytes, writable: false);
                            await bitmap.SetSourceAsync(pngStream.AsRandomAccessStream());
                            decoded = true;
                        }
                    }
                    if (decoded)
                        content.Children.Add(new Image { Source = bitmap, MaxHeight = 160, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform });
                }
                string origin = Uri.TryCreate(source, UriKind.Absolute, out var address) && address.Scheme is "http" or "https"
                    ? address.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
                    : "页面内嵌图片 · " + DownloadSite(document);
                content.Children.Add(new TextBlock { Text = "图片来源：" + origin, TextWrapping = TextWrapping.Wrap, MaxLines = 4 });
                if (!SameDocument()) return;
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot, Title = "将当前网页图片存入媒体库？",
                    Content = content,
                    PrimaryButtonText = "加密保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
                };
                if (await WorkspaceDialogs.ShowAsync(dialog) != ContentDialogResult.Primary || !SameDocument()) return;
            }
            var token = ResourceDocumentToken;
            // A confirmed reader selection must keep the exact image shown in the dialog.
            // The separate native collection command can still discover higher-resolution alternatives.
            var found = !confirm && CanPickPageResources ? await DiscoverPageResourcesAsync(token, source) : null;
            if (!SameDocument() || token.IsCancellationRequested) return;
            if (found?.Items.FirstOrDefault() is { } image) { QueuePageResources([image]); return; }

            // The reader can display a blob or a standalone cached image which no
            // longer has a matching element. Keep the existing native save path.
            var record = new Models.BrowserDownloadItem("网页图片");
            string? site = DownloadSite(document);
            record.QueueForVault(async (progress, ct) =>
            {
                var (bytes, name) = await ReadPageImageAsync(core, source, ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    using var input = new MemoryStream(bytes, writable: false);
                    var (item, duplicate) = await VaultService.Instance.ImportWebResourceAsync(input, name, site, progress, ct);
                    return new(item, duplicate);
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }, token);
            BrowserDownloads.AddResources([record]);
            NotifyResourceQueue([record]);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn("Save page image: " + ex.GetType().Name);
            if (SmokeTest.Enabled) SmokeTest.Report($"image save failed: {ex.GetType().Name} ({ex.HResult:X8}); {ex.StackTrace}");
            if (SameDocument()) ShowImageSaveNotice("未能保存图片", ex is InvalidDataException ? ex.Message :
                "请等待图片加载完成后重试。", InfoBarSeverity.Warning);
        }
        finally { _imageSavePending = false; }
    }

    private void ShowImageSaveNotice(string title, string detail, InfoBarSeverity severity)
    {
        BrowserErrorBar.Severity = severity;
        BrowserErrorBar.ActionButton.Visibility = Visibility.Collapsed;
        BrowserErrorBar.Title = title;
        BrowserErrorBar.Message = detail;
        UiMotion.Open(BrowserErrorBar);
    }

    private static async Task<(byte[] Bytes, string Name)> ReadPageImageAsync(CoreWebView2 core, string source, CancellationToken token)
    {
        const int maxEncoded = (MaxImageBytes + 2) / 3 * 4;
        if (source.Length > maxEncoded + 1024) throw new InvalidDataException("直接保存支持 32 MB 以内的图片。");
        using var tree = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.getResourceTree", "{}").AsTask(token));
        var frame = tree.RootElement.GetProperty("frameTree");
        string frameId = frame.GetProperty("frame").GetProperty("id").GetString()!;
        string mime, content, stem = "网页图片";
        bool encoded = true;
        bool percentEscaped = false;
        if (source.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            int comma = source.IndexOf(',');
            if (comma < 0) throw new InvalidDataException("网页返回了无效的图片。");
            string header = source[5..comma];
            mime = header.Split(';')[0];
            encoded = header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
            content = source[(comma + 1)..];
            percentEscaped = !encoded;
            if (encoded && content.Contains('%')) content = Uri.UnescapeDataString(content);
        }
        else if (source.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
        {
            // Use an isolated JS world so a webpage cannot replace fetch/FileReader.
            // The only fetch here reads a blob URL in this document.
            using var world = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.createIsolatedWorld",
                JsonSerializer.Serialize(new { frameId, worldName = "StealthWorkspace.ImageReader" })).AsTask(token));
            int contextId = world.RootElement.GetProperty("executionContextId").GetInt32();
            string expression = $$"""
                (async () => {
                    const blob = await (await fetch({{JsonSerializer.Serialize(source)}})).blob();
                    if (!blob.type.startsWith('image/') || !blob.size || blob.size > {{MaxImageBytes}}) return null;
                    return await new Promise((resolve,reject) => {
                        const reader = new FileReader();
                        reader.onload = () => resolve(reader.result); reader.onerror = reject;
                        reader.readAsDataURL(blob);
                    });
                })()
                """;
            using var evaluation = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                JsonSerializer.Serialize(new { expression, contextId, awaitPromise = true, returnByValue = true })).AsTask(token));
            var result = evaluation.RootElement.GetProperty("result");
            if (!result.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("图片无法读取，或超过了 32 MB 的直接保存上限。");
            string data = value.GetString()!;
            int split = data.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
            if (split < 5) throw new InvalidDataException("网页返回了无效的图片。");
            mime = data[5..split];
            content = data[(split + 8)..];
        }
        else
        {
            if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new InvalidDataException("此图片地址不能直接保存。");
            string url = source.Split('#')[0];
            var image = frame.GetProperty("resources").EnumerateArray().FirstOrDefault(r =>
                r.GetProperty("url").GetString() == url && r.GetProperty("type").GetString() == "Image");
            if (image.ValueKind == JsonValueKind.Undefined)
            {
                var top = frame.GetProperty("frame");
                if (top.GetProperty("url").GetString()?.Split('#')[0] != url ||
                    top.GetProperty("mimeType").GetString()?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true)
                    throw new InvalidDataException("浏览器未找到已加载的图片，请刷新图片后重试。");
                image = top;
            }
            if (image.TryGetProperty("contentSize", out var size) && size.GetDouble() > MaxImageBytes)
                throw new InvalidDataException("直接保存支持 32 MB 以内的图片。");
            mime = image.GetProperty("mimeType").GetString() ?? "";
            using var resource = await GetPageResourceContentAsync(core, frameId, url, token);
            encoded = resource.RootElement.GetProperty("base64Encoded").GetBoolean();
            content = resource.RootElement.GetProperty("content").GetString() ?? "";
            string segment = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(uri.AbsolutePath)).Trim('.', ' ');
            if (!string.IsNullOrWhiteSpace(segment)) stem = segment.Replace("..", "_");
        }
        return await Task.Run(() => DecodePageImage(mime, content, stem, encoded, percentEscaped), token);
    }

    private static async Task<JsonDocument> GetPageResourceContentAsync(CoreWebView2 core, string frameId, string url, CancellationToken token)
    {
        // Chromium lists cached resources without the Page domain enabled, but
        // only returns their bytes while that domain is active.
        var gate = ImageCacheReaders.GetValue(core, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        try
        {
            await core.CallDevToolsProtocolMethodAsync("Page.enable", "{}").AsTask().WaitAsync(TimeSpan.FromSeconds(6), token);
            string response = await core.CallDevToolsProtocolMethodAsync("Page.getResourceContent",
                JsonSerializer.Serialize(new { frameId, url })).AsTask().WaitAsync(TimeSpan.FromSeconds(15), token);
            return await Task.Run(() => JsonDocument.Parse(response), token);
        }
        finally
        {
            try { await core.CallDevToolsProtocolMethodAsync("Page.disable", "{}").AsTask().WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception ex) { AppLog.Warn("Finish cached image read: " + ex.GetType().Name); }
            gate.Release();
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CoreWebView2, SemaphoreSlim> ImageCacheReaders = new();

    private static (byte[] Bytes, string Name) DecodePageImage(string mime, string content, string stem, bool encoded, bool percentEscaped)
    {
        const int maxEncoded = (MaxImageBytes + 2) / 3 * 4;
        string name = PageImageFileName(stem, mime);
        if (content.Length == 0 || (encoded ? content.Length > maxEncoded : Encoding.UTF8.GetByteCount(content) > MaxImageBytes))
            throw new InvalidDataException("图片为空，或超过了 32 MB 的直接保存上限。");
        byte[] bytes;
        if (encoded) bytes = Convert.FromBase64String(content);
        else
        {
            bytes = Encoding.UTF8.GetBytes(percentEscaped ? content.Replace("+", "%2B") : content);
            if (percentEscaped)
            {
                byte[] escaped = bytes;
                bytes = System.Net.WebUtility.UrlDecodeToBytes(escaped, 0, escaped.Length)!;
                if (!ReferenceEquals(bytes, escaped)) CryptographicOperations.ZeroMemory(escaped);
            }
        }
        if (bytes.Length == 0 || bytes.Length > MaxImageBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new InvalidDataException("图片为空，或超过了 32 MB 的直接保存上限。");
        }
        return (bytes, name);
    }

    private static string PageImageFileName(string stem, string mime)
    {
        string extension = mime.Split(';')[0].Trim().ToLowerInvariant() switch
        {
            "image/png" or "image/apng" => ".png", "image/jpeg" or "image/jpg" => ".jpg",
            "image/webp" => ".webp", "image/gif" => ".gif", "image/bmp" => ".bmp",
            "image/avif" => ".avif", "image/svg+xml" => ".svg", "image/heic" => ".heic", "image/heif" => ".heif",
            "image/x-icon" or "image/vnd.microsoft.icon" => ".ico", "image/tiff" => ".tif",
            _ => throw new InvalidDataException("此网页图片格式暂不支持直接保存。")
        };
        return BrowserDownloadPath.SanitizeName(stem + extension);
    }
}
