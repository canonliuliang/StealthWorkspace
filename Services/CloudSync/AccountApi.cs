using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace StealthWorkspace.Services.CloudSync;

internal sealed partial class StealthCloudApiClient
{
    internal const int PartBytes = 8 * 1024 * 1024;
    private readonly bool _v2;
    private long _baseRevision;
    private string? _stage;
    internal CloudRotation? Rotation { get; init; }
    internal long ServerRevision => _baseRevision;

    internal StealthCloudApiClient(CloudSyncConfig config) : this(config.ServerUrl, config.AccessToken)
        => _v2 = config.Protocol == 2;

    private async Task<T> AccountPostAsync<T>(string path, object body, bool signed, CancellationToken ct, HttpMethod? method = null)
    {
        using var req = CreateRequest(method ?? HttpMethod.Post, "v2/" + path, JsonBody(body), signed);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.BadRequest && path == "auth/verify")
            throw new ArgumentException("验证码错误或已失效，请检查后重试。");
        if (resp.StatusCode == HttpStatusCode.BadRequest && path == "auth/code")
            throw new ArgumentException("请输入有效的邮箱地址。");
        if (resp.StatusCode == HttpStatusCode.Forbidden && path == "auth/code")
            throw new InvalidOperationException("安全验证已过期或未通过，请重新发送验证码。");
        await EnsureSuccessAsync(resp, "账号操作", ct);
        return JsonSerializer.Deserialize<T>(await ReadJsonAsync(resp.Content, ct), JsonOptions)
            ?? throw new InvalidDataException("账号服务响应无效。");
    }

    internal Task<EmailChallenge> SendCodeAsync(string email, string? verification, CancellationToken ct) =>
        AccountPostAsync<EmailChallenge>("auth/code", verification == null ? new { email } : new { email, verification }, false, ct);

    internal Task<VerifiedMailbox> VerifyCodeAsync(SignInChallenge challenge, string code, string deviceId, string deviceName, CancellationToken ct) =>
        AccountPostAsync<VerifiedMailbox>("auth/verify", new { email = challenge.Email, challengeId = challenge.Challenge.ChallengeId,
            code, deviceId, deviceName, appVersion = SafeAppVersion() }, false, ct);

    internal Task<JsonElement> RenameDeviceAsync(string deviceName, CancellationToken ct) =>
        AccountPostAsync<JsonElement>("devices/current", new { deviceName }, true, ct, HttpMethod.Patch);

    internal async Task AuthorizeVaultAsync(CloudSyncConfig config, string authHashHex, string kdfSaltHex, int kdfIterations, bool bind, CancellationToken ct)
    {
        var result = await AccountPostAsync<VaultAccessResult>("vaults/access",
            new { authHashHex, kdfSaltHex, kdfIterations, bind }, true, ct);
        if (!result.Ok) throw new InvalidDataException("未能验证此保险箱。");
        if (config.NeedsMigration)
        {
            if (string.IsNullOrEmpty(result.SessionId) || string.IsNullOrEmpty(result.AccessToken) || result.ExpiresAtUtc == null)
                throw new InvalidDataException("旧账号迁移尚未完成。");
            config.SessionId = result.SessionId;
            config.TokenExpiresUtc = result.ExpiresAtUtc;
            config.AccessToken = result.AccessToken;
            SetAccessToken(result.AccessToken);
            config.NeedsMigration = false;
        }
        config.VaultSalt = kdfSaltHex;
        config.VaultIterations = kdfIterations;
        config.VaultBound = true;
    }

    internal async Task UploadMediaAsync(CloudSyncBlobEntry blob, string path, Action<long> progress, CancellationToken ct)
    {
        if (!_v2)
        {
            await UploadBlobAsync(blob.Name, path, blob.Sha256, progress, ct);
            return;
        }
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
        if (file.Length != blob.Length) throw new IOException("媒体文件已变动。");
        using var full = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(blob.Length, PartBytes));
        List<string> parts = [];
        try
        {
            for (long off = 0; off < blob.Length; off += PartBytes)
            {
                int size = (int)Math.Min(PartBytes, blob.Length - off);
                await file.ReadExactlyAsync(buffer.AsMemory(0,size),ct);
                full.AppendData(buffer,0,size);
                string sha = Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0,size)));
                string endpoint = "v2/sync/parts/" + sha;
                using var check = CreateRequest(HttpMethod.Head,endpoint,authenticated:true);
                using var existing = await _http.SendAsync(check,HttpCompletionOption.ResponseHeadersRead,ct);
                if (existing.StatusCode == HttpStatusCode.NotFound)
                {
                    using var put = CreateRequest(HttpMethod.Put,endpoint,new ByteArrayContent(buffer,0,size),true);
                    using var sent = await _http.SendAsync(put,HttpCompletionOption.ResponseHeadersRead,ct);
                    await EnsureSuccessAsync(sent,"上传加密分段",ct);
                }
                else
                {
                    await EnsureSuccessAsync(existing,"检查断点",ct);
                    if (existing.Content.Headers.ContentLength != size ||
                        !existing.Headers.TryGetValues("x-stealth-sha256", out var hashes) ||
                        !string.Equals(hashes.SingleOrDefault(),sha,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("云端分段校验失败。");
                }
                parts.Add(sha);
                progress(size);
            }
            if (!Convert.ToHexString(full.GetHashAndReset()).Equals(blob.Sha256,StringComparison.OrdinalIgnoreCase))
                throw new IOException("媒体在传输时发生变化，请重试。");
            blob.Parts = parts.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray:true); }
    }

    internal async Task<string> DownloadMediaAsync(CloudSyncBlobEntry blob, string destination, Action<long> progress, CancellationToken ct)
    {
        if (blob.Parts == null) return await DownloadBlobAsync(blob.Name,destination,blob.Length,progress,ct);
        if (!_v2) throw new InvalidDataException("请升级同步服务后再恢复分段媒体。");
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
        using var full = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            foreach (string sha in blob.Parts)
            {
                int size = (int)Math.Min(PartBytes,blob.Length-output.Length);
                using var req = CreateRequest(HttpMethod.Get,"v2/sync/parts/"+sha,authenticated:true);
                using var resp = await _http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct);
                await EnsureSuccessAsync(resp,"下载加密分段",ct);
                if (resp.Content.Headers.ContentLength is long length && length != size)
                    throw new InvalidDataException("分段长度不匹配。");
                using var input = await resp.Content.ReadAsStreamAsync(ct);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int remaining = size;
                while (true)
                {
                    int read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(remaining + 1,buffer.Length)),ct);
                    if (read == 0) break;
                    if (read > remaining) throw new InvalidDataException("分段超出声明长度。");
                    await output.WriteAsync(buffer.AsMemory(0,read),ct);
                    hash.AppendData(buffer,0,read);
                    full.AppendData(buffer,0,read);
                    remaining -= read;
                    progress(read);
                }
                if (remaining != 0 || !sha.Equals(Convert.ToHexString(hash.GetHashAndReset()), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("下载分段校验失败。");
            }
            if (output.Length != blob.Length) throw new InvalidDataException("分段不完整。");
            return Convert.ToHexString(full.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray:true); }
    }
}
