using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace StealthWorkspace.Services.CloudSync;

internal sealed record CloudKdfParams(string KdfSaltHex, int KdfIterations);
internal sealed record CloudAuthResult(string UserId, string Email, string AccessToken, DateTime ExpiresAtUtc, string? SessionId = null);
internal sealed record CloudHealthResult(bool Ok, string Service, string Storage, long MaxBlobBytes, int AccountProtocol = 0,
    bool EmailLogin = false, long PartBytes = 0, bool HumanVerification = false, bool EmailTest = false);
internal sealed record CloudRevokeSessionResult(bool Ok, string? RevokedSessionId, bool RevokedCurrent);
internal sealed record CloudRevokeOthersResult(bool Ok, int RevokedCount);

internal sealed partial class StealthCloudApiClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private string? _accessToken;

    internal StealthCloudApiClient(string serverUrl, string? accessToken = null)
    {
        if (string.IsNullOrWhiteSpace(serverUrl) && !string.IsNullOrWhiteSpace(accessToken))
            throw new InvalidOperationException("登录记录缺少服务器地址，请重新登录。");
        _baseUri = ValidateServerUrl(serverUrl);
        _accessToken = accessToken;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    internal void SetAccessToken(string? token) => _accessToken = token;

    public void Dispose() => _http.Dispose();

    internal static Uri ValidateServerUrl(string rawUrl)
    {
        string value = string.IsNullOrWhiteSpace(rawUrl) ? CloudSyncConfig.DefaultServerUrl : rawUrl.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
            throw new ArgumentException("同步服务器地址格式无效。");
        if (uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("同步服务器地址不能包含凭据、查询或片段。");
        if (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback))
        {
            string normalized = uri.AbsoluteUri.TrimEnd('/') + "/";
            return new Uri(normalized, UriKind.Absolute);
        }
        throw new ArgumentException("同步服务器必须使用 HTTPS 安全连接。");
    }

    private Uri BuildUri(string relativePath) => new(_baseUri, relativePath.TrimStart('/'));

    private static string SafeAppVersion()
    {
        try { return AppInfo.ProductVersion; }
        catch { return string.Empty; }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath, HttpContent? content = null, bool authenticated = true)
    {
        if (_v2 && relativePath.StartsWith("v1/", StringComparison.Ordinal))
        {
            relativePath = relativePath switch
            {
                "v1/sync/overview" => "v2/devices",
                _ when relativePath.StartsWith("v1/auth/sessions/", StringComparison.Ordinal) =>
                    "v2/devices/" + relativePath["v1/auth/sessions/".Length..],
                _ => "v2/" + relativePath[3..]
            };
        }
        var req = new HttpRequestMessage(method, BuildUri(relativePath));
        string appVer = SafeAppVersion();
        if (!string.IsNullOrWhiteSpace(appVer))
            req.Headers.TryAddWithoutValidation("x-stealth-app-version", appVer);
        if (authenticated && !string.IsNullOrWhiteSpace(_accessToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        if (content != null) req.Content = content;
        return req;
    }

    private static HttpContent JsonBody(object payload) =>
        new StringContent(JsonSerializer.Serialize(payload, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");

    private static async Task<string> ReadJsonAsync(HttpContent content, CancellationToken ct)
    {
        await content.LoadIntoBufferAsync(1024 * 1024, ct);
        return await content.ReadAsStringAsync(ct);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        string? serverMessage = null;
        try
        {
            string body = await ReadJsonAsync(response.Content, ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String)
                serverMessage = errProp.GetString();
        }
        catch { }

        string msg = !string.IsNullOrWhiteSpace(serverMessage)
            ? serverMessage
            : $"{operation}失败（HTTP {(int)response.StatusCode} {response.ReasonPhrase}）。";
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException(msg);
        throw new HttpRequestException(msg, null, response.StatusCode);
    }

    internal async Task<CloudHealthResult> HealthAsync(CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Get, "health", authenticated: false);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(resp, "检查云服务状态", ct);
        string text = await ReadJsonAsync(resp.Content, ct);
        return JsonSerializer.Deserialize<CloudHealthResult>(text, JsonOptions)
            ?? throw new InvalidDataException("无法解析云服务响应。");
    }

    internal async Task<CloudKdfParams> GetKdfParamsAsync(string email, CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Post, "v1/auth/kdf", JsonBody(new { email }), authenticated: false);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(resp, "获取账号密钥参数", ct);
        string text = await ReadJsonAsync(resp.Content, ct);
        var dto = JsonSerializer.Deserialize<CloudKdfParams>(text, JsonOptions)
            ?? throw new InvalidDataException("服务器返回了无效的密钥参数。");
        if (dto.KdfSaltHex is not { Length: 32 } || !dto.KdfSaltHex.All(Uri.IsHexDigit) ||
            dto.KdfIterations is < 100_000 or > 2_000_000)
            throw new InvalidDataException("服务器返回的密钥参数不完整。");
        return dto;
    }

    internal async Task<CloudAuthResult> RegisterAsync(
        string email,
        string kdfSaltHex,
        int kdfIterations,
        string authHashHex,
        string deviceId,
        string deviceName,
        CancellationToken ct)
    {
        using var req = CreateRequest(
            HttpMethod.Post,
            "v1/auth/register",
            JsonBody(new { email, kdfSaltHex, kdfIterations, authHashHex, deviceId, deviceName, appVersion = SafeAppVersion() }),
            authenticated: false);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(resp, "注册云端同步账号", ct);
        string text = await ReadJsonAsync(resp.Content, ct);
        return JsonSerializer.Deserialize<CloudAuthResult>(text, JsonOptions)
            ?? throw new InvalidDataException("注册响应无效。");
    }

    internal async Task<CloudAuthResult> LoginAsync(
        string email,
        string authHashHex,
        string deviceId,
        string deviceName,
        CancellationToken ct)
    {
        using var req = CreateRequest(
            HttpMethod.Post,
            "v1/auth/login",
            JsonBody(new { email, authHashHex, deviceId, deviceName, appVersion = SafeAppVersion() }),
            authenticated: false);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(resp, "登录云端同步账号", ct);
        string text = await ReadJsonAsync(resp.Content, ct);
        return JsonSerializer.Deserialize<CloudAuthResult>(text, JsonOptions)
            ?? throw new InvalidDataException("登录响应无效。");
    }

    internal async Task LogoutAsync(CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Post, "v1/auth/logout", authenticated: true);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode != HttpStatusCode.Unauthorized) await EnsureSuccessAsync(resp, "退出账号", ct);
    }

    internal async Task<CloudSyncOverview> GetOverviewAsync(CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Get, "v1/sync/overview", authenticated: true);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(resp, "获取云端设备与同步状态", ct);
        string text = await ReadJsonAsync(resp.Content, ct);
        var dto = JsonSerializer.Deserialize<CloudSyncOverview>(text, JsonOptions)
            ?? throw new InvalidDataException("无法解析云端状态概览响应。");
        return new CloudSyncOverview(
            dto.UserId ?? string.Empty,
            dto.Email ?? string.Empty,
            dto.Revision,
            string.IsNullOrWhiteSpace(dto.Storage) ? "d1" : dto.Storage,
            dto.MaxBlobBytes,
            dto.Usage ?? new CloudSyncStorageUsage(0, 0, 0, 0, 0, null),
            dto.Devices ?? [], dto.Events ?? [], dto.Admin);
    }

    internal async Task<bool> RevokeSessionAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("设备会话标识无效。");
        using var req = CreateRequest(
            HttpMethod.Delete,
            "v1/auth/sessions/" + Uri.EscapeDataString(sessionId.Trim()),
            authenticated: true);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(resp, "远程下线设备", ct);
        string text = await ReadJsonAsync(resp.Content, ct);
        var dto = JsonSerializer.Deserialize<CloudRevokeSessionResult>(text, JsonOptions);
        return dto?.RevokedCurrent ?? false;
    }

    internal async Task<int> RevokeOtherSessionsAsync(CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Post, "v1/auth/sessions/revoke-others", authenticated: true);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(resp, "下线其他全部设备", ct);
        string text = await ReadJsonAsync(resp.Content, ct);
        var dto = JsonSerializer.Deserialize<CloudRevokeOthersResult>(text, JsonOptions);
        return dto?.RevokedCount ?? 0;
    }

    internal async Task RotatePasswordAsync(
        string currentAuthHashHex,
        string newKdfSaltHex,
        int newKdfIterations,
        string newAuthHashHex,
        CancellationToken ct)
    {
        using var req = CreateRequest(
            HttpMethod.Post,
            "v1/auth/rotate",
            JsonBody(new { currentAuthHashHex, newKdfSaltHex, newKdfIterations, newAuthHashHex }),
            authenticated: true);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(resp, "同步轮换云端主密码", ct);
    }

    internal async Task<byte[]?> GetManifestAsync(CancellationToken ct) =>
        await GetBytesAsync("v1/sync/manifest", ct);

    internal async Task PutManifestAsync(byte[] payload, long revision, IReadOnlyList<CloudSyncBlobEntry> blobs, CancellationToken ct)
    {
        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var req = CreateRequest(HttpMethod.Put, "v1/sync/manifest", content, authenticated: true);
        req.Headers.TryAddWithoutValidation("x-stealth-revision", revision.ToString());
        if (_v2)
        {
            req.Headers.Add("x-stealth-base-revision", _baseRevision.ToString());
            req.Headers.Add("x-stealth-stage", _stage ?? throw new InvalidOperationException("缺少待提交目录。"));
        }
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(resp, "提交云端同步清单", ct);
        if (_v2)
        {
            var index = blobs.SelectMany(b=>b.Parts ?? []).Select(hash=>hash.ToLowerInvariant())
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            foreach (var parts in index.Chunk(384))
                await AccountPostAsync<JsonElement>("sync/index",new { stage = _stage, parts },true,ct);
            using var commit = CreateRequest(HttpMethod.Post, "v2/sync/commit",
                JsonBody(new { stage = _stage, baseRevision = _baseRevision, revision, rotate = Rotation, partCount = index.Length }), true);
            using var committed = await _http.SendAsync(commit, HttpCompletionOption.ResponseHeadersRead, ct);
            await EnsureSuccessAsync(committed, "确认云端版本", ct);
        }
    }

    internal async Task<byte[]?> GetCatalogAsync(CancellationToken ct) =>
        await GetBytesAsync("v1/sync/catalog", ct);

    internal async Task PutCatalogAsync(byte[] payload, CancellationToken ct)
    {
        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var req = CreateRequest(HttpMethod.Put, "v1/sync/catalog", content, authenticated: true);
        if (_v2) req.Headers.Add("x-stealth-base-revision", _baseRevision.ToString());
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(resp, "上传加密目录", ct);
        if (_v2) _stage = resp.Headers.GetValues("x-stealth-stage").Single();
    }

    internal async Task UploadBlobAsync(string blobName, string filePath, string sha256Hex, Action<long>? onBytesSent, CancellationToken ct)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var content = new ProgressStreamContent(stream, onBytesSent);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var req = CreateRequest(HttpMethod.Put, "v1/sync/blobs/" + Uri.EscapeDataString(blobName), content, authenticated: true);
        req.Headers.TryAddWithoutValidation("x-stealth-sha256", sha256Hex);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(resp, "上传加密媒体", ct);
    }

    internal async Task<string> DownloadBlobAsync(string blobName, string destinationPath, long expectedLength, Action<long>? onBytesReceived, CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Get, "v1/sync/blobs/" + Uri.EscapeDataString(blobName), authenticated: true);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(resp, "下载加密媒体", ct);

        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var input = await resp.Content.ReadAsStreamAsync(ct);
        if (expectedLength < 0 || resp.Content.Headers.ContentLength is long length && length != expectedLength)
            throw new InvalidDataException("云端媒体文件长度与清单不符。");
        using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            total += read;
            if (total > expectedLength)
                throw new InvalidDataException("云端媒体文件大小超出清单声明长度。");
            hasher.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            onBytesReceived?.Invoke(read);
        }
        if (total != expectedLength)
            throw new InvalidDataException("云端媒体文件下载不完整。");
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    internal async Task DeleteBlobAsync(string blobName, CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Delete, "v1/sync/blobs/" + Uri.EscapeDataString(blobName), authenticated: true);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent or HttpStatusCode.OK) return;
        await EnsureSuccessAsync(resp, "清理云端旧媒体块", ct);
    }

    private async Task<byte[]?> GetBytesAsync(string relativePath, CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Get, relativePath, authenticated: true);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (_v2 && relativePath == "v1/sync/manifest" && (resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.NotFound))
        {
            if (!resp.Headers.TryGetValues("x-stealth-revision", out var headers) ||
                !long.TryParse(headers.FirstOrDefault(), out _baseRevision) || _baseRevision < 0)
                throw new InvalidDataException("云端版本无效。");
        }
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(resp, "拉取云端同步数据", ct);
        await resp.Content.LoadIntoBufferAsync(16 * 1024 * 1024, ct);
        return await resp.Content.ReadAsByteArrayAsync(ct);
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
