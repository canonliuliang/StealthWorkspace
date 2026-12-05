using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace StealthWorkspace.Services.CloudSync;

internal interface ICloudSyncBackend : IDisposable
{
    Task TestConnectionAsync(CancellationToken ct);
    Task<byte[]?> GetBytesAsync(string key, CancellationToken ct);
    Task PutBytesAsync(string key, byte[] payload, CancellationToken ct);
    Task<(bool Exists, long Length)> HeadAsync(string key, CancellationToken ct);
    Task UploadFileAsync(string key, string filePath, string sha256Hex, Action<long>? onBytesSent, CancellationToken ct);
    Task<string> DownloadFileAsync(string key, string destinationPath, long expectedLength, Action<long>? onBytesReceived, CancellationToken ct);
    Task DeleteAsync(string key, CancellationToken ct);
}

internal static class CloudSyncBackendFactory
{
    internal static ICloudSyncBackend Create(CloudSyncConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.Provider switch
        {
            CloudSyncProvider.SyncFolder => new FolderCloudSyncBackend(config),
            CloudSyncProvider.S3Compatible => new S3CloudSyncBackend(config),
            CloudSyncProvider.WebDav => new WebDavCloudSyncBackend(config),
            _ => throw new NotSupportedException("不支持的云同步存储类型。")
        };
    }

    internal static Uri ValidateEndpoint(string rawUrl, bool allowInsecureLocalHttp, string fieldLabel)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? uri))
            throw new ArgumentException($"{fieldLabel} 格式无效，请填写完整 URL（例如 https://...）。");
        if (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return uri;
        if (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            (uri.IsLoopback || allowInsecureLocalHttp))
            return uri;
        throw new ArgumentException($"{fieldLabel} 必须使用 HTTPS 安全连接（本地回环或显式允许的局域网地址除外）。");
    }

    internal static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    internal static string NormalizePrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return string.Empty;
        var segments = prefix.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0 && s != "." && s != "..");
        return string.Join("/", segments);
    }

    internal static string EncodeUriPath(string path)
    {
        var sb = new StringBuilder(path.Length + 16);
        foreach (byte b in Encoding.UTF8.GetBytes(path))
        {
            char c = (char)b;
            bool unreserved = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                || c is '-' or '_' or '.' or '~' or '/';
            if (unreserved) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}

/// <summary>
/// Zero-dependency AWS Signature V4 S3-compatible client (Cloudflare R2, AWS S3, MinIO, Backblaze B2, OSS, COS).
/// Uses path-style addressing for universal endpoint compatibility.
/// </summary>
internal sealed class S3CloudSyncBackend : ICloudSyncBackend
{
    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly string _bucket;
    private readonly string _region;
    private readonly string _prefix;
    private readonly string _accessKey;
    private readonly string _secretKey;

    internal S3CloudSyncBackend(CloudSyncConfig config)
    {
        _endpoint = CloudSyncBackendFactory.ValidateEndpoint(config.Endpoint, config.AllowInsecureLocalHttp, "S3 / R2 端点地址");
        _bucket = (config.Bucket ?? string.Empty).Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(_bucket) || _bucket.Contains('/') || _bucket.Contains('\\'))
            throw new ArgumentException("Bucket 名称不能为空或包含路径分隔符。");
        _region = string.IsNullOrWhiteSpace(config.Region) ? "auto" : config.Region.Trim();
        _prefix = CloudSyncBackendFactory.NormalizePrefix(config.Prefix);
        _accessKey = (config.AccessKeyId ?? string.Empty).Trim();
        _secretKey = (config.SecretAccessKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(_accessKey) || string.IsNullOrWhiteSpace(_secretKey))
            throw new ArgumentException("请填写 Access Key ID 和 Secret Access Key。");
        _http = CloudSyncBackendFactory.CreateHttpClient();
    }

    public void Dispose() => _http.Dispose();

    private Uri BuildObjectUri(string key, out string canonicalPath)
    {
        string cleanKey = key.TrimStart('/');
        string fullKey = string.IsNullOrEmpty(_prefix) ? cleanKey : $"{_prefix}/{cleanKey}";
        string basePath = _endpoint.AbsolutePath.TrimEnd('/');
        string rawPath = $"{basePath}/{_bucket}/{fullKey}";
        canonicalPath = CloudSyncBackendFactory.EncodeUriPath(rawPath);
        string authority = _endpoint.IsDefaultPort
            ? $"{_endpoint.Scheme}://{_endpoint.Host}"
            : $"{_endpoint.Scheme}://{_endpoint.Host}:{_endpoint.Port}";
        return new Uri(authority + canonicalPath, UriKind.Absolute);
    }

    private HttpRequestMessage CreateSignedRequest(HttpMethod method, string key, string payloadSha256Hex, HttpContent? content = null)
    {
        Uri uri = BuildObjectUri(key, out string canonicalPath);
        DateTime utcNow = DateTime.UtcNow;
        string amzDate = utcNow.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
        string dateStamp = utcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string hostHeader = _endpoint.IsDefaultPort ? _endpoint.Host : $"{_endpoint.Host}:{_endpoint.Port}";
        string shaLower = payloadSha256Hex.ToLowerInvariant();

        string canonicalHeaders = $"host:{hostHeader}\nx-amz-content-sha256:{shaLower}\nx-amz-date:{amzDate}\n";
        const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";
        string canonicalRequest = $"{method.Method}\n{canonicalPath}\n\n{canonicalHeaders}\n{signedHeaders}\n{shaLower}";
        string canonicalHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))).ToLowerInvariant();

        string credentialScope = $"{dateStamp}/{_region}/s3/aws4_request";
        string stringToSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{credentialScope}\n{canonicalHash}";

        byte[] kDate = HmacSha256(Encoding.UTF8.GetBytes("AWS4" + _secretKey), dateStamp);
        byte[] kRegion = HmacSha256(kDate, _region);
        byte[] kService = HmacSha256(kRegion, "s3");
        byte[] kSigning = HmacSha256(kService, "aws4_request");
        string signature = Convert.ToHexString(HmacSha256(kSigning, stringToSign)).ToLowerInvariant();

        var request = new HttpRequestMessage(method, uri);
        if (content != null) request.Content = content;
        request.Headers.Host = hostHeader;
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", shaLower);
        request.Headers.TryAddWithoutValidation("Authorization",
            $"AWS4-HMAC-SHA256 Credential={_accessKey}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}");
        return request;
    }

    private static byte[] HmacSha256(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    private static readonly string EmptyPayloadHash =
        Convert.ToHexString(SHA256.HashData(Array.Empty<byte>())).ToLowerInvariant();

    public async Task TestConnectionAsync(CancellationToken ct)
    {
        using var request = CreateSignedRequest(HttpMethod.Head, "sync-v1/manifest.sealed", EmptyPayloadHash);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound)
            return;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException($"存储访问被拒绝（HTTP {(int)response.StatusCode}），请检查 Access Key、Secret Key 与 Bucket 读写权限。");
        throw new HttpRequestException($"连接云端存储失败（HTTP {(int)response.StatusCode} {response.ReasonPhrase}）。");
    }

    public async Task<byte[]?> GetBytesAsync(string key, CancellationToken ct)
    {
        using var request = CreateSignedRequest(HttpMethod.Get, key, EmptyPayloadHash);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureSuccess(response, "下载同步数据");
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task PutBytesAsync(string key, byte[] payload, CancellationToken ct)
    {
        string hash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var request = CreateSignedRequest(HttpMethod.Put, key, hash, content);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        EnsureSuccess(response, "上传同步数据");
    }

    public async Task<(bool Exists, long Length)> HeadAsync(string key, CancellationToken ct)
    {
        using var request = CreateSignedRequest(HttpMethod.Head, key, EmptyPayloadHash);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return (false, 0);
        EnsureSuccess(response, "检查远端文件");
        return (true, response.Content.Headers.ContentLength ?? 0);
    }

    public async Task UploadFileAsync(string key, string filePath, string sha256Hex, Action<long>? onBytesSent, CancellationToken ct)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var content = new ProgressStreamContent(stream, onBytesSent);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var request = CreateSignedRequest(HttpMethod.Put, key, sha256Hex, content);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        EnsureSuccess(response, "上传加密媒体");
    }

    public async Task<string> DownloadFileAsync(string key, string destinationPath, long expectedLength, Action<long>? onBytesReceived, CancellationToken ct)
    {
        using var request = CreateSignedRequest(HttpMethod.Get, key, EmptyPayloadHash);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        EnsureSuccess(response, "下载加密媒体");
        return await StreamToFileAndHashAsync(response, destinationPath, expectedLength, onBytesReceived, ct);
    }

    public async Task DeleteAsync(string key, CancellationToken ct)
    {
        using var request = CreateSignedRequest(HttpMethod.Delete, key, EmptyPayloadHash);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent or HttpStatusCode.OK) return;
        EnsureSuccess(response, "清理过期云端对象");
    }

    internal static async Task<string> StreamToFileAndHashAsync(
        HttpResponseMessage response,
        string destinationPath,
        long expectedLength,
        Action<long>? onBytesReceived,
        CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var input = await response.Content.ReadAsStreamAsync(ct);
        using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            total += read;
            if (expectedLength > 0 && total > expectedLength)
                throw new InvalidDataException("云端媒体文件大小超出清单声明长度。");
            hasher.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            onBytesReceived?.Invoke(read);
        }
        if (expectedLength > 0 && total != expectedLength)
            throw new InvalidDataException("云端媒体文件下载不完整。");
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException($"{operation}被拒绝（HTTP {(int)response.StatusCode}），请检查凭据或存储桶权限。");
        throw new HttpRequestException($"{operation}失败（HTTP {(int)response.StatusCode} {response.ReasonPhrase}）。");
    }
}

/// <summary>
/// Zero-dependency RFC 4918 WebDAV client (Jianguoyun, Nextcloud, OwnCloud, Synology/QNAP NAS, Alist).
/// </summary>
internal sealed class WebDavCloudSyncBackend : ICloudSyncBackend
{
    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private readonly string _prefix;
    private readonly AuthenticationHeaderValue? _authHeader;
    private readonly HashSet<string> _ensuredDirs = new(StringComparer.OrdinalIgnoreCase);

    internal WebDavCloudSyncBackend(CloudSyncConfig config)
    {
        Uri raw = CloudSyncBackendFactory.ValidateEndpoint(config.WebDavUrl, config.AllowInsecureLocalHttp, "WebDAV 目录地址");
        string normalized = raw.AbsoluteUri.EndsWith('/') ? raw.AbsoluteUri : raw.AbsoluteUri + "/";
        _baseUri = new Uri(normalized, UriKind.Absolute);
        _prefix = CloudSyncBackendFactory.NormalizePrefix(config.Prefix);
        if (!string.IsNullOrEmpty(config.WebDavUsername) || !string.IsNullOrEmpty(config.WebDavPassword))
        {
            string pair = $"{config.WebDavUsername ?? string.Empty}:{config.WebDavPassword ?? string.Empty}";
            _authHeader = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(pair)));
        }
        _http = CloudSyncBackendFactory.CreateHttpClient();
    }

    public void Dispose() => _http.Dispose();

    private Uri BuildUri(string relativePath, bool isDirectory = false)
    {
        string clean = relativePath.Trim('/');
        string full = string.IsNullOrEmpty(_prefix) ? clean : (string.IsNullOrEmpty(clean) ? _prefix : $"{_prefix}/{clean}");
        string encoded = CloudSyncBackendFactory.EncodeUriPath(full);
        if (isDirectory && encoded.Length > 0 && !encoded.EndsWith('/')) encoded += "/";
        return new Uri(_baseUri, encoded);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, Uri uri, HttpContent? content = null)
    {
        var req = new HttpRequestMessage(method, uri);
        if (_authHeader != null) req.Headers.Authorization = _authHeader;
        if (content != null) req.Content = content;
        return req;
    }

    private async Task EnsureParentDirectoriesAsync(string key, CancellationToken ct)
    {
        string clean = key.TrimStart('/');
        string full = string.IsNullOrEmpty(_prefix) ? clean : $"{_prefix}/{clean}";
        int lastSlash = full.LastIndexOf('/');
        if (lastSlash <= 0) return;

        string[] parts = full[..lastSlash].Split('/', StringSplitOptions.RemoveEmptyEntries);
        string current = string.Empty;
        foreach (string part in parts)
        {
            current = string.IsNullOrEmpty(current) ? part : $"{current}/{part}";
            if (_ensuredDirs.Contains(current)) continue;
            Uri dirUri = new Uri(_baseUri, CloudSyncBackendFactory.EncodeUriPath(current) + "/");
            using var req = CreateRequest(new HttpMethod("MKCOL"), dirUri);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.IsSuccessStatusCode || resp.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.MovedPermanently or HttpStatusCode.Conflict)
            {
                _ensuredDirs.Add(current);
                continue;
            }
            EnsureSuccess(resp, "创建 WebDAV 目录");
        }
    }

    public async Task TestConnectionAsync(CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Head, BuildUri("sync-v1/manifest.sealed"));
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound) return;
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException($"WebDAV 鉴权失败（HTTP {(int)resp.StatusCode}），请检查账号、应用密码与目录权限。");
        // Fallback OPTIONS check for WebDAV servers returning 405 on HEAD for missing parents
        using var optReq = CreateRequest(HttpMethod.Options, _baseUri);
        using var optResp = await _http.SendAsync(optReq, HttpCompletionOption.ResponseHeadersRead, ct);
        if (optResp.IsSuccessStatusCode) return;
        EnsureSuccess(optResp, "连接 WebDAV 服务器");
    }

    public async Task<byte[]?> GetBytesAsync(string key, CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Get, BuildUri(key));
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureSuccess(resp, "下载 WebDAV 同步数据");
        return await resp.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task PutBytesAsync(string key, byte[] payload, CancellationToken ct)
    {
        await EnsureParentDirectoriesAsync(key, ct);
        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var req = CreateRequest(HttpMethod.Put, BuildUri(key), content);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        EnsureSuccess(resp, "上传 WebDAV 同步数据");
    }

    public async Task<(bool Exists, long Length)> HeadAsync(string key, CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Head, BuildUri(key));
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return (false, 0);
        EnsureSuccess(resp, "检查 WebDAV 文件");
        return (true, resp.Content.Headers.ContentLength ?? 0);
    }

    public async Task UploadFileAsync(string key, string filePath, string sha256Hex, Action<long>? onBytesSent, CancellationToken ct)
    {
        await EnsureParentDirectoriesAsync(key, ct);
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var content = new ProgressStreamContent(stream, onBytesSent);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var req = CreateRequest(HttpMethod.Put, BuildUri(key), content);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        EnsureSuccess(resp, "上传 WebDAV 加密媒体");
    }

    public async Task<string> DownloadFileAsync(string key, string destinationPath, long expectedLength, Action<long>? onBytesReceived, CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Get, BuildUri(key));
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        EnsureSuccess(resp, "下载 WebDAV 加密媒体");
        return await S3CloudSyncBackend.StreamToFileAndHashAsync(resp, destinationPath, expectedLength, onBytesReceived, ct);
    }

    public async Task DeleteAsync(string key, CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Delete, BuildUri(key));
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent or HttpStatusCode.OK) return;
        EnsureSuccess(resp, "删除过期 WebDAV 文件");
    }

    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException($"{operation}被拒绝（HTTP {(int)response.StatusCode}），请检查 WebDAV 账号与应用密码。");
        throw new HttpRequestException($"{operation}失败（HTTP {(int)response.StatusCode} {response.ReasonPhrase}）。");
    }
}

internal sealed class ProgressStreamContent : HttpContent
{
    private readonly Stream _source;
    private readonly Action<long>? _onBytesSent;

    internal ProgressStreamContent(Stream source, Action<long>? onBytesSent)
    {
        _source = source;
        _onBytesSent = onBytesSent;
    }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        byte[] buffer = new byte[128 * 1024];
        int read;
        while ((read = await _source.ReadAsync(buffer.AsMemory())) > 0)
        {
            await stream.WriteAsync(buffer.AsMemory(0, read));
            _onBytesSent?.Invoke(read);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        if (_source.CanSeek)
        {
            length = _source.Length - _source.Position;
            return true;
        }
        length = 0;
        return false;
    }
}

/// <summary>
/// Local or cloud-drive synced folder backend (OneDrive, iCloud Drive, Dropbox, Jianguoyun sync folder, NAS SMB).
/// Every write is atomic (.tmp -> Move overwrite) so cloud sync daemons never observe partial frames.
/// </summary>
internal sealed class FolderCloudSyncBackend : ICloudSyncBackend
{
    private readonly string _root;

    internal FolderCloudSyncBackend(CloudSyncConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.SyncFolderPath))
            throw new ArgumentException("请选择同步文件夹路径（例如 OneDrive 中的文件夹）。");
        string full = Path.GetFullPath(config.SyncFolderPath.Trim());
        string vaultDataRoot = Path.GetFullPath(AppPaths.DataRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string normalizedFull = full.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (normalizedFull.StartsWith(vaultDataRoot, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("同步文件夹不能放在 Stealth 内部保险箱目录中，请选择外部目录（如 OneDrive\\StealthSync）。");
        _root = full;
    }

    public void Dispose() { }

    private string ResolvePath(string key)
    {
        string relative = key.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        string combined = Path.GetFullPath(Path.Combine(_root, relative));
        string rootPrefix = _root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("同步路径超出目标目录边界。");
        return combined;
    }

    public Task TestConnectionAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_root);
        string probe = Path.Combine(_root, ".stealth-sync-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            throw new IOException($"无法读写所选同步文件夹（{_root}）：{ex.Message}", ex);
        }
        return Task.CompletedTask;
    }

    public async Task<byte[]?> GetBytesAsync(string key, CancellationToken ct)
    {
        string path = ResolvePath(key);
        if (!File.Exists(path)) return null;
        return await File.ReadAllBytesAsync(path, ct);
    }

    public async Task PutBytesAsync(string key, byte[] payload, CancellationToken ct)
    {
        string target = ResolvePath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, payload, ct);
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) { try { File.Delete(temp); } catch { } }
        }
    }

    public Task<(bool Exists, long Length)> HeadAsync(string key, CancellationToken ct)
    {
        string path = ResolvePath(key);
        if (!File.Exists(path)) return Task.FromResult((false, 0L));
        return Task.FromResult((true, new FileInfo(path).Length));
    }

    public async Task UploadFileAsync(string key, string filePath, string sha256Hex, Action<long>? onBytesSent, CancellationToken ct)
    {
        string target = ResolvePath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var src = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            using (var dst = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
            {
                byte[] buf = new byte[128 * 1024];
                int read;
                while ((read = await src.ReadAsync(buf.AsMemory(), ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, read), ct);
                    onBytesSent?.Invoke(read);
                }
            }
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) { try { File.Delete(temp); } catch { } }
        }
    }

    public async Task<string> DownloadFileAsync(string key, string destinationPath, long expectedLength, Action<long>? onBytesReceived, CancellationToken ct)
    {
        string srcPath = ResolvePath(key);
        if (!File.Exists(srcPath))
            throw new FileNotFoundException($"同步文件夹中缺少加密媒体文件：{key}（请等待 OneDrive/网盘同步完成后重试）", srcPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        using var src = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buf = new byte[128 * 1024];
        long total = 0;
        int read;
        while ((read = await src.ReadAsync(buf.AsMemory(), ct)) > 0)
        {
            total += read;
            if (expectedLength > 0 && total > expectedLength)
                throw new InvalidDataException("同步文件夹中的加密媒体大小超出清单声明。");
            hasher.AppendData(buf, 0, read);
            await dst.WriteAsync(buf.AsMemory(0, read), ct);
            onBytesReceived?.Invoke(read);
        }
        if (expectedLength > 0 && total != expectedLength)
            throw new InvalidDataException("加密媒体尚未从网盘完整下载，请稍后重试。");
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        string path = ResolvePath(key);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }
}
