using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;
using StealthWorkspace.Models;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    private static readonly Lazy<string> ResourceDiscoveryScript = new(() => LoadResourceScript("BrowserResourceDiscovery.js"));
    private static readonly Lazy<string> ResourceTransferScript = new(() => LoadResourceScript("BrowserResourceTransfer.js"));
    private static readonly Lazy<string> ResourceThumbnailScript = new(() => LoadResourceScript("BrowserResourceThumbnail.js"));
    private readonly object _pageResourceOwner = new();
    private BrowserResourceDocument? _resourceScanDocument;

    private static string LoadResourceScript(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("StealthWorkspace.Assets." + name)
            ?? throw new InvalidOperationException("找不到网页资源组件。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal async Task<BrowserResourceSnapshot> DiscoverPageResourcesAsync(CancellationToken token = default, string? source = null,
        int limit = 256, bool matchVideo = false)
    {
        if (!CanAccessDownloads || _retainedForDownloads || !IsForegroundTab || _hookedCore is not { } core ||
            !TryCreateWebUri(core.Source, out _))
            throw new InvalidOperationException("请先打开一个网页。");
        ulong navigation = _imageDocumentId;
        string page = core.Source;
        var lifetime = ResourceDocumentToken;
        var document = _resourceScanDocument;
        if (document == null || document.Lifetime != lifetime || document.NavigationId != navigation || document.Address != page)
        {
            var tree = await ResourceProtocolAsync(core, "Page.getFrameTree", new { }, token);
            string frame = tree.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString()!;
            var world = await ResourceProtocolAsync(core, "Page.createIsolatedWorld",
                new { frameId = frame, worldName = "StealthWorkspace.ResourceCollection" }, token);
            lifetime.ThrowIfCancellationRequested();
            int contextId = world.GetProperty("executionContextId").GetInt32();
            document = _resourceScanDocument is { } existing && existing.Lifetime == lifetime && existing.ContextId == contextId
                ? existing : new BrowserResourceDocument(_pageResourceOwner, navigation, page, frame, contextId, lifetime, ReadResourcePreviewAsync);
            RequireResourceDocument(core, document, token);
            _resourceScanDocument = document;
        }
        RequireResourceDocument(core, document, token);
        if (source?.Length > (MaxImageBytes + 2L) / 3 * 4 + 1024) throw new InvalidDataException("此内嵌图片过大。");
        // A direct native selection already contains the full inline image.
        // Do not send a second multi-megabyte copy back into the renderer.
        if (source is { Length: > 8192 }) return new([], false);
        var evaluation = await ResourceProtocolAsync(core, "Runtime.evaluate", new
        {
            expression = $"{ResourceDiscoveryScript.Value}({JsonSerializer.Serialize(source)},{Math.Clamp(limit, 1, 4096)},{ResourceThumbnailScript.Value},{JsonSerializer.Serialize(document.CachedPreviewIds())},{(matchVideo ? "true" : "false")})",
            contextId = document.ContextId, awaitPromise = true, returnByValue = true
        }, token);
        RequireResourceDocument(core, document, token);
        if (!IsForegroundTab) throw new OperationCanceledException();
        JsonElement value = ResourceValue(evaluation);
        var items = new List<BrowserPageResource>();
        foreach (var row in value.GetProperty("items").EnumerateArray())
        {
            var addresses = row.GetProperty("addresses").EnumerateArray().Select(s => s.GetString()!)
                .Where(s => s.Length <= 8192 && IsCollectibleAddress(s)).Take(5).ToArray();
            if (addresses.Length == 0 || !Enum.TryParse<BrowserResourceKind>(row.GetProperty("kind").GetString(), out var kind)) continue;
            string? thumbnail = row.GetProperty("thumbnail").GetString();
            int previewId = row.GetProperty("previewId").GetInt32();
            if (thumbnail is { Length: > 0 and <= 48000 }) document.StoreThumbnail(previewId, Convert.FromBase64String(thumbnail));
            items.Add(new BrowserPageResource
            {
                Document = document, Addresses = addresses, Kind = kind, LoadedImage = row.GetProperty("loaded").GetString(),
                DisplayName = BrowserDownloadPath.SanitizeName(row.GetProperty("name").GetString()!),
                Width = row.GetProperty("width").GetInt32(), Height = row.GetProperty("height").GetInt32(), PreviewId = previewId,
                HasOriginalCandidate = row.GetProperty("original").GetBoolean(), HasDeclaredOriginal = row.GetProperty("declaredOriginal").GetBoolean(),
                NetworkMedia = row.GetProperty("networkMedia").GetBoolean(), PlayerId = row.GetProperty("playerId").GetInt32()
            });
        }
        return new(items, value.GetProperty("truncated").GetBoolean());
    }

    private static bool IsCollectibleAddress(string address) =>
        address.StartsWith("inline-image:", StringComparison.Ordinal) || address.StartsWith("blob:", StringComparison.Ordinal) ||
        (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0);

    private void RequireResourceDocument(CoreWebView2 core, BrowserResourceDocument document, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        document.Lifetime.ThrowIfCancellationRequested();
        if (!CanAccessDownloads || _retainedForDownloads || !ReferenceEquals(_pageResourceOwner, document.Owner) ||
            !ReferenceEquals(core, _hookedCore) || _imageDocumentId != document.NavigationId || core.Source != document.Address)
            throw new OperationCanceledException("来源网页已关闭或发生变化。");
    }

    internal async Task<(Stream Content, string Name, bool UsedFallback, long? ContentLength, bool IsDisplayedVersion)> OpenPageResourceAsync(
        BrowserPageResource resource, CancellationToken token, IProgress<double>? progress = null)
    {
        var core = _hookedCore ?? throw new OperationCanceledException("来源网页已关闭。");
        RequireResourceDocument(core, resource.Document, token);
        Exception? failure = null;
        bool onlyAccessFailures = true;
        for (int i = 0; i < resource.Addresses.Length; i++)
        {
            string address = resource.Addresses[i];
            try
            {
                if (address == resource.LoadedImage && resource.Kind == BrowserResourceKind.Image &&
                    Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                {
                    var cached = await TryReadCachedResourceAsync(core, resource, address, token);
                    if (cached != null) return (cached.Value.Stream, cached.Value.Name, i > 0, cached.Value.Stream.Length, true);
                }
                bool description = resource.Kind == BrowserResourceKind.Image && IsSameOriginFileDescription(resource.Document.Address, address);
                var fetched = await OpenBrowserTransferAsync(core, resource, address, token, progress, description);
                bool displayed = address == resource.LoadedImage ||
                    (fetched.FinalAddress is { Length: > 0 } finalAddress && finalAddress == resource.LoadedImage);
                if (i == 0 && resource.HasOriginalCandidate && !displayed) resource.Document.MarkOriginalVerified(resource.Key);
                return (fetched.Stream, fetched.Name, i > 0, fetched.Size, displayed);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                RequireResourceDocument(core, resource.Document, token);
                if (ex is not BrowserResourceAccessException) { onlyAccessFailures = false; failure = ex; }
                else if (onlyAccessFailures) failure = ex;
            }
        }
        if (onlyAccessFailures && failure is BrowserResourceAccessException denied) throw denied;
        throw failure is InvalidDataException safe ? safe :
            new InvalidDataException("无法读取资源。请检查网络、登录状态或网站的下载权限，再重试。");
    }

    private async Task<(Stream Stream, string Name)?> TryReadCachedResourceAsync(CoreWebView2 core,
        BrowserPageResource resource, string address, CancellationToken token, int byteLimit = MaxImageBytes, bool bitmapOnly = false)
    {
        var document = resource.Document;
        var lookup = document.CachedImages;
        // A lazy or recycled gallery may add images after the first lookup.
        // Refresh only an expired miss, and share the in-flight result.
        if (lookup == null || (lookup.IsCompletedSuccessfully && !lookup.Result.ContainsKey(address) &&
            Environment.TickCount64 - document.CachedImagesAt >= 2000))
        {
            document.CachedImagesAt = Environment.TickCount64;
            lookup = document.CachedImages = CachedResourceMetadataAsync(core, document, document.Lifetime);
        }
        try
        {
            var metadata = await lookup.WaitAsync(token);
            RequireResourceDocument(core, document, token);
            if (!metadata.TryGetValue(address, out var image) || image.Size > byteLimit ||
                (bitmapOnly && image.Mime is not ("image/jpeg" or "image/png" or "image/webp" or "image/gif"))) return null;
            using var payload = await GetPageResourceContentAsync(core, document.FrameId, address, token);
            string baseName = Path.GetFileNameWithoutExtension(ResourceFileName(address, resource.DisplayName));
            string name = PageImageFileName(baseName, image.Mime);
            // Keep the original bytes for indicated binary data, and avoid an
            // extra immutable UTF-16 copy of the Base64 text for cached images.
            var decoded = await Task.Run(() =>
            {
                var content = payload.RootElement.GetProperty("content");
                if (payload.RootElement.GetProperty("base64Encoded").GetBoolean()) return content.GetBytesFromBase64();
                string value = content.GetString()!;
                // A textual DevTools result has already been decoded. When its
                // UTF-8 representation differs in size, fetch the actual file.
                return Encoding.UTF8.GetByteCount(value) == image.Size ? Encoding.UTF8.GetBytes(value) : [];
            }, token);
            try
            {
                RequireResourceDocument(core, document, token);
                if (decoded.Length is 0 || decoded.Length > byteLimit) { CryptographicOperations.ZeroMemory(decoded); return null; }
                return (new ClearedImageStream(decoded), name);
            }
            catch { CryptographicOperations.ZeroMemory(decoded); throw; }
        }
        catch (OperationCanceledException) { if (ReferenceEquals(document.CachedImages, lookup) && lookup.IsCanceled) document.CachedImages = null; throw; }
        catch
        {
            if (lookup.IsFaulted && ReferenceEquals(document.CachedImages, lookup)) document.CachedImages = null;
            RequireResourceDocument(core, document, token);
            return null; // Chromium may evict an image between discovery and selection.
        }
    }

    private async Task<Dictionary<string, (string Mime, long Size)>> CachedResourceMetadataAsync(
        CoreWebView2 core, BrowserResourceDocument document, CancellationToken token)
    {
        string json = await core.CallDevToolsProtocolMethodAsync("Page.getResourceTree", "{}").AsTask()
            .WaitAsync(TimeSpan.FromSeconds(12), token);
        RequireResourceDocument(core, document, token);
        return await Task.Run(() =>
        {
            var images = new Dictionary<string, (string, long)>(StringComparer.Ordinal);
            using var tree = JsonDocument.Parse(json);
            var frame = tree.RootElement.GetProperty("frameTree");
            if (frame.GetProperty("frame").GetProperty("id").GetString() != document.FrameId) return images;
            int addressChars = 0;
            foreach (var item in frame.GetProperty("resources").EnumerateArray())
            {
                if (item.GetProperty("type").GetString() != "Image" ||
                    !item.TryGetProperty("contentSize", out var size) || !size.TryGetInt64(out long bytes) || bytes is <= 0 or > MaxImageBytes ||
                    !item.TryGetProperty("mimeType", out var mimeType)) continue;
                string? url = item.GetProperty("url").GetString(), mime = mimeType.GetString();
                if (url is { Length: <= 8192 } && mime?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true &&
                    images.TryAdd(url, (mime, bytes))) addressChars += url.Length;
                if (images.Count >= 4096 || addressChars >= 2 * 1024 * 1024) break;
            }
            return images;
        }, token);
    }

    private sealed class ClearedImageStream : MemoryStream
    {
        private readonly byte[] _content;
        internal ClearedImageStream(byte[] content) : base(content, writable: false) => _content = content;
        protected override void Dispose(bool disposing)
        {
            if (disposing) CryptographicOperations.ZeroMemory(_content);
            base.Dispose(disposing);
        }
    }

    private static async Task<JsonElement> ResourceProtocolAsync(CoreWebView2 core, string method, object parameters,
        CancellationToken token, int seconds = 45)
    {
        token.ThrowIfCancellationRequested();
        string result = await core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(parameters)).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(seconds), token);
        using var parsed = JsonDocument.Parse(result);
        return parsed.RootElement.Clone();
    }

    private static JsonElement ResourceValue(JsonElement evaluation)
    {
        if (evaluation.TryGetProperty("exceptionDetails", out _) ||
            !evaluation.GetProperty("result").TryGetProperty("value", out var value))
            throw new InvalidDataException("浏览器无法读取资源，请检查网络、登录状态或网站权限。");
        return value;
    }

    private async Task<(Stream Stream, string Name, long? Size, string? FinalAddress)> OpenBrowserTransferAsync(CoreWebView2 core,
        BrowserPageResource item, string address, CancellationToken token, IProgress<double>? progress, bool allowFileDescription)
    {
        RequireResourceDocument(core, item.Document, token);
        var evaluation = await ResourceProtocolAsync(core, "Runtime.evaluate", new
        {
            expression = ResourceTransferScript.Value, contextId = item.Document.ContextId, returnByValue = false
        }, token);
        if (!evaluation.GetProperty("result").TryGetProperty("objectId", out var handle))
            throw new InvalidDataException("来源网页已变化，请刷新资源列表。");
        string remote = handle.GetString()!;
        bool released = false;
        try
        {
            RequireResourceDocument(core, item.Document, token);
            var info = ResourceValue(await ResourceProtocolAsync(core, "Runtime.callFunctionOn", new
            {
                objectId = remote, functionDeclaration = "function(...a){ return this.open(...a); }",
                arguments = new object[] { new { value = address }, new { value = allowFileDescription }, new { value = item.NetworkMedia },
                    new { value = item.Kind is BrowserResourceKind.Audio or BrowserResourceKind.Video }, new { value = item.PlayerId } },
                awaitPromise = true, returnByValue = true
            }, token));
            RequireResourceDocument(core, item.Document, token);
            if (info.TryGetProperty("error", out var error))
            {
                if (error.GetString() == "restricted") throw MediaPermissionChanged();
                if (info.TryGetProperty("status", out var status) && status.TryGetInt32(out int code) && code >= 400)
                {
                    if (code is 401 or 403) throw new BrowserResourceAccessException($"网站拒绝访问（HTTP {code}）。请确认网页权限后重新选择。");
                    if (code == 410) throw new BrowserResourceAccessException("网站已移除此文件（HTTP 410）。请从网页重新选择。");
                    throw new InvalidDataException($"网站返回 HTTP {code}，请检查资源或登录状态后重试。");
                }
                throw new InvalidDataException(error.GetString() == "expired" ? "内嵌图片已失效，请刷新资源列表。" :
                    "网站未返回完整的可保存资源，可能需要登录或使用网站的下载入口。");
            }
            if (allowFileDescription && info.TryGetProperty("description", out var html))
            {
                await ReleaseResourceHandleAsync(core, remote);
                released = true;
                string? page = info.GetProperty("documentUrl").GetString();
                if (!IsSameOriginFileDescription(item.Document.Address, page)) throw new InvalidDataException("原图说明页已更改。");
                string? original = await Task.Run(() => DeclaredFileOriginal(page!, html.GetString()!), token);
                if (original == null) throw new InvalidDataException("说明页没有可用的原图链接。");
                RequireResourceDocument(core, item.Document, token);
                return await OpenBrowserTransferAsync(core, item, original, token, progress, allowFileDescription: false);
            }
            var lengthElement = info.GetProperty("length");
            long? length = lengthElement.ValueKind == JsonValueKind.Number && lengthElement.TryGetInt64(out long count) ? count : null;
            byte[] prefix = Convert.FromBase64String(info.GetProperty("prefix").GetString()!);
            try
            {
                string name = ResolveResourceName(item, address, info, prefix);
                return (new BrowserResourceReadStream(this, core, item.Document, remote, token, prefix, length, progress), name, length,
                    info.GetProperty("finalAddress").GetString());
            }
            catch { CryptographicOperations.ZeroMemory(prefix); throw; }
        }
        catch
        {
            if (!released) await ReleaseResourceHandleAsync(core, remote);
            throw;
        }
    }

    private static BrowserResourceAccessException MediaPermissionChanged() =>
        new("网站已限制此媒体的下载。请使用网页提供的入口，或在权限变更后重新选择。");

    private static bool IsSameOriginFileDescription(string document, string? candidate) =>
        Uri.TryCreate(document, UriKind.Absolute, out var page) && Uri.TryCreate(candidate, UriKind.Absolute, out var url) &&
        url.Scheme is "http" or "https" && url.UserInfo.Length == 0 && url.Scheme == page.Scheme &&
        url.IdnHost == page.IdnHost && url.Port == page.Port &&
        Uri.UnescapeDataString(url.AbsolutePath).StartsWith("/wiki/File:", StringComparison.OrdinalIgnoreCase);

    // Parse the bounded text without a browsing context or resource loader.
    // Only the file page's explicit original-file link is eligible for one hop.
    internal static string? DeclaredFileOriginal(string page, string html)
    {
        if (html.Length > 512 * 1024 || !IsSameOriginFileDescription(page, page)) return null;
        using var parsed = new HtmlParser(new HtmlParserOptions { IsScripting = false }).ParseDocument(html);
        if (parsed.QuerySelector("input[type=password i]") != null) return null;
        var link = parsed.QuerySelector(".fullImageLink > a[href]");
        string? href = link?.GetAttribute("href");
        if (href is not { Length: > 0 and <= 8192 } || !Uri.TryCreate(new Uri(page), href, out var file) ||
            file.Scheme is not ("http" or "https") || file.UserInfo.Length != 0 || IsSameOriginFileDescription(page, file.AbsoluteUri)) return null;
        string extension = Path.GetExtension(Uri.UnescapeDataString(file.AbsolutePath)).ToLowerInvariant();
        if (extension is not (".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp" or ".avif" or ".heic" or ".heif" or ".svg" or ".tif" or ".tiff" or ".ico") &&
            link?.GetAttribute("type")?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true) return null;
        return file.AbsoluteUri;
    }

    private static async Task ReleaseResourceHandleAsync(CoreWebView2 core, string remote)
    {
        try
        {
            await ResourceProtocolAsync(core, "Runtime.callFunctionOn", new
            {
                objectId = remote, functionDeclaration = "function(){ this.close(); }", returnByValue = true
            }, CancellationToken.None, 2);
        }
        catch { } // Navigating destroys the originating JS context and its handles.
        try { await ResourceProtocolAsync(core, "Runtime.releaseObject", new { objectId = remote }, CancellationToken.None, 2); }
        catch { }
    }

    private static string ResourceFileName(string address, string fallback)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
        {
            string segment = Path.GetFileName(Uri.UnescapeDataString(url.AbsolutePath));
            if (!string.IsNullOrWhiteSpace(segment)) return BrowserDownloadPath.SanitizeName(segment);
        }
        return fallback;
    }

    private static string ResolveResourceName(BrowserPageResource item, string address, JsonElement info, ReadOnlySpan<byte> prefix)
    {
        if (prefix.IsEmpty) throw new InvalidDataException("网站返回了空文件。");
        string fileName = item.Kind == BrowserResourceKind.Image ? ResourceFileName(address, item.DisplayName) : item.DisplayName;
        if (!Path.HasExtension(fileName) && Path.HasExtension(item.DisplayName)) fileName = item.DisplayName;
        if (ContentDispositionHeaderValue.TryParse(info.GetProperty("disposition").GetString(), out var disposition) &&
            (disposition.FileNameStar ?? disposition.FileName)?.Trim('"') is { Length: > 0 } suggested)
            fileName = BrowserDownloadPath.SanitizeName(Path.GetFileName(suggested));
        string mime = info.GetProperty("mime").GetString()!, suffix = Path.GetExtension(fileName).ToLowerInvariant();
        if (string.IsNullOrEmpty(suffix)) suffix = Path.GetExtension(item.DisplayName).ToLowerInvariant();
        string start = Encoding.UTF8.GetString(prefix).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        if (start.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) || start.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("网站返回了网页，请确认登录状态或资源是否仍可访问。");
        string extension = item.Kind switch
        {
            BrowserResourceKind.Image => ImageSignature(prefix, start),
            BrowserResourceKind.Audio when mime.StartsWith("audio/", StringComparison.Ordinal) || mime == "application/ogg" => mime switch
            {
                "audio/mpeg" or "audio/mp3" => ".mp3", "audio/mp4" or "audio/x-m4a" => ".m4a",
                "audio/aac" => ".aac", "audio/wav" or "audio/wave" or "audio/x-wav" => ".wav",
                "audio/flac" or "audio/x-flac" => ".flac", "audio/ogg" or "application/ogg" => suffix == ".opus" ? ".opus" : ".ogg",
                "audio/opus" => ".opus", _ => ""
            },
            BrowserResourceKind.Video when mime.StartsWith("video/", StringComparison.Ordinal) => mime switch
            {
                "video/mp4" or "video/x-m4v" => ".mp4", "video/webm" => ".webm", "video/quicktime" => ".mov",
                "video/x-matroska" => ".mkv", "video/x-msvideo" => ".avi", "video/x-ms-wmv" => ".wmv", _ => ""
            },
            BrowserResourceKind.Document => mime switch
            {
                "application/pdf" when prefix.IndexOf("%PDF-"u8) >= 0 => ".pdf", "application/epub+zip" => ".epub",
                "text/plain" when suffix == ".pdf" => prefix.IndexOf("%PDF-"u8) >= 0 ? ".pdf" : "",
                "text/plain" => suffix == ".csv" ? ".csv" : ".txt", "text/csv" => ".csv",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => ".docx",
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => ".xlsx",
                "application/vnd.openxmlformats-officedocument.presentationml.presentation" => ".pptx",
                "application/vnd.oasis.opendocument.text" => ".odt", "application/vnd.oasis.opendocument.spreadsheet" => ".ods",
                "application/vnd.oasis.opendocument.presentation" => ".odp", "application/msword" => ".doc",
                "application/vnd.ms-excel" => ".xls", "application/vnd.ms-powerpoint" => ".ppt",
                "application/zip" or "application/x-zip-compressed" => suffix is ".docx" or ".xlsx" or ".pptx" or ".epub" or ".odt" or ".ods" or ".odp" ? suffix : ".zip",
                "application/x-7z-compressed" => ".7z",
                _ => ""
            },
            _ => ""
        };
        if (extension.Length == 0 && mime is "" or "application/octet-stream" or "binary/octet-stream")
        {
            if (item.Kind == BrowserResourceKind.Document && prefix.IndexOf("%PDF-"u8) >= 0) extension = ".pdf";
            else if (item.Kind == BrowserResourceKind.Document && prefix.StartsWith("PK"u8) &&
                suffix is ".zip" or ".docx" or ".xlsx" or ".pptx" or ".epub" or ".odt" or ".ods" or ".odp") extension = suffix;
            else if (item.Kind == BrowserResourceKind.Video && prefix.Length >= 12 && prefix.Slice(4, 4).SequenceEqual("ftyp"u8))
                extension = suffix == ".mov" ? suffix : ".mp4";
            else if (item.Kind == BrowserResourceKind.Audio && prefix.StartsWith("ID3"u8)) extension = ".mp3";
            else if (item.Kind == BrowserResourceKind.Audio && prefix.Length >= 12 && prefix.StartsWith("RIFF"u8) &&
                prefix.Slice(8, 4).SequenceEqual("WAVE"u8)) extension = ".wav";
        }
        if (extension.Length == 0) throw new InvalidDataException("返回的文件与所选资源类型不符，可能是登录页、播放列表或已失效的链接。");
        return BrowserDownloadPath.SanitizeName(Path.GetFileNameWithoutExtension(fileName) + extension);
    }

    private static string ImageSignature(ReadOnlySpan<byte> data, string start)
    {
        if (data.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return ".png";
        if (data.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return ".jpg";
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) return ".gif";
        if (data.StartsWith("RIFF"u8) && data.Length >= 12 && data.Slice(8, 4).SequenceEqual("WEBP"u8)) return ".webp";
        if (data.StartsWith("BM"u8)) return ".bmp";
        if (data.StartsWith(new byte[] { 0, 0, 1, 0 })) return ".ico";
        if (data.StartsWith("II*\0"u8) || data.StartsWith("MM\0*"u8)) return ".tif";
        if (data.Length >= 16 && data.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            if (data.IndexOf("avif"u8) >= 0 || data.IndexOf("avis"u8) >= 0) return ".avif";
            if (data.IndexOf("heic"u8) >= 0 || data.IndexOf("heix"u8) >= 0 || data.IndexOf("mif1"u8) >= 0) return ".heic";
        }
        if (start.StartsWith('<'))
        {
            try
            {
                using var xml = System.Xml.XmlReader.Create(new StringReader(start), new System.Xml.XmlReaderSettings
                {
                    DtdProcessing = System.Xml.DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 2048
                });
                if (xml.MoveToContent() == System.Xml.XmlNodeType.Element && xml.LocalName == "svg" &&
                    xml.NamespaceURI is "" or "http://www.w3.org/2000/svg") return ".svg";
            }
            catch (System.Xml.XmlException) { }
        }
        return "";
    }

    // The vault reads on a worker thread. Only WebView2 operations are
    // dispatched to its UI apartment. At most one transfer block is retained.
    private sealed class BrowserResourceReadStream(BrowserTabControl owner, CoreWebView2 core,
        BrowserResourceDocument document, string remote, CancellationToken taskToken, byte[] prefix,
        long? length, IProgress<double>? progress) : Stream
    {
        private readonly DispatcherQueue _dispatcher = owner.DispatcherQueue;
        private readonly string _readParameters = JsonSerializer.Serialize(new
        {
            objectId = remote, functionDeclaration = "function(){ return this.read(); }", awaitPromise = true, returnByValue = true
        });
        private readonly SemaphoreSlim _reads = new(1);
        private readonly CancellationTokenSource _closing = new();
        private readonly object _gate = new();
        private byte[] _block = prefix;
        private int _offset;
        private long _position;
        private bool _eof;
        private Task? _cleanup;

        public override bool CanRead => _cleanup == null;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length ?? throw new NotSupportedException();
        public override long Position { get => Interlocked.Read(ref _position); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return 0;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(taskToken, cancellationToken, _closing.Token);
            var token = linked.Token;
            await _reads.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_eof) return 0;
                if (_offset == _block.Length)
                {
                    string raw = await OnDispatcherAsync(async () =>
                    {
                        owner.RequireResourceDocument(core, document, token);
                        string response = await core.CallDevToolsProtocolMethodAsync("Runtime.callFunctionOn", _readParameters)
                            .AsTask().WaitAsync(TimeSpan.FromSeconds(45), token);
                        owner.RequireResourceDocument(core, document, token);
                        return response;
                    }, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    // Decode on the vault worker without materializing another
                    // block-sized immutable Base64 string on the UI thread.
                    if (raw.Length > 6 * 256 * 1024 + 2048) throw new InvalidDataException("浏览器返回了无效的数据块。");
                    if (TryDecodeIntoDestination(raw, buffer.Span, out int written)) return Advance(written);
                    using var message = JsonDocument.Parse(raw);
                    var block = ResourceValue(message.RootElement);
                    if (block.ValueKind == JsonValueKind.Object && block.TryGetProperty("error", out var error) &&
                        error.GetString() == "restricted") throw MediaPermissionChanged();
                    var next = block.GetBytesFromBase64();
                    if (next.Length > 192 * 1024) throw new InvalidDataException("浏览器返回了无效的数据块。");
                    if (next.Length == 0)
                    {
                        _eof = true;
                        if (length.HasValue && _position != length.Value) throw new EndOfStreamException("文件传输中断。");
                        return 0;
                    }
                    _block = next;
                    _offset = 0;
                }
                int count = Math.Min(buffer.Length, _block.Length - _offset);
                _block.AsMemory(_offset, count).CopyTo(buffer);
                CryptographicOperations.ZeroMemory(_block.AsSpan(_offset, count));
                _offset += count;
                return Advance(count);
            }
            finally { _reads.Release(); }
        }

        private int Advance(int count)
        {
            _position += count;
            if (length > 0) progress?.Report(Math.Min(1, (double)_position / length.Value));
            return count;
        }

        private static bool TryDecodeIntoDestination(string response, Span<byte> destination, out int written)
        {
            // Chromium's compact string reply can go straight into the vault's
            // bounded input buffer. Other JSON layouts, escapes, partial reads,
            // error objects and EOF retain the normal protocol parser below.
            const string start = "{\"result\":{\"type\":\"string\",\"value\":\"";
            const string end = "\"}}";
            written = 0;
            if (!response.StartsWith(start, StringComparison.Ordinal) || !response.EndsWith(end, StringComparison.Ordinal)) return false;
            int chars = response.Length - start.Length - end.Length;
            if (chars is <= 0 or > 256 * 1024 || (chars & 3) != 0) return false;
            return Convert.TryFromBase64Chars(response.AsSpan(start.Length, chars), destination, out written) && written > 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_dispatcher.HasThreadAccess) throw new InvalidOperationException("请使用异步读取。");
            return ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        }
        private Task<T> OnDispatcherAsync<T>(Func<Task<T>> operation, CancellationToken token)
        {
            if (_dispatcher.HasThreadAccess) return operation();
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_dispatcher.TryEnqueue(async () =>
            {
                try { token.ThrowIfCancellationRequested(); completion.TrySetResult(await operation()); }
                catch (OperationCanceledException ex) { completion.TrySetCanceled(ex.CancellationToken); }
                catch (Exception ex) { completion.TrySetException(ex); }
            })) throw new OperationCanceledException("来源窗口已关闭。");
            return completion.Task.WaitAsync(token);
        }
        private Task CloseAsync()
        {
            lock (_gate) return _cleanup ??= CloseCoreAsync();
        }
        private async Task CloseCoreAsync()
        {
            _closing.Cancel();
            await _reads.WaitAsync().ConfigureAwait(false);
            try { CryptographicOperations.ZeroMemory(_block); _block = Array.Empty<byte>(); }
            finally { _reads.Release(); }
            try
            {
                await OnDispatcherAsync(async () => { await ReleaseResourceHandleAsync(core, remote); return true; }, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch { } // The window and its renderer may have already closed.
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) _ = CloseAsync();
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync()
        {
            await CloseAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
