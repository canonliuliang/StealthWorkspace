using System.Net;
using System.Security.Cryptography;

namespace StealthWorkspace.Services.CloudSync;

public sealed partial class CloudSyncService
{
    internal static async Task<SignInChallenge> RequestCodeAsync(string email, string server, CancellationToken ct,
        Func<Uri,CancellationToken,Task<string>>? verifyHuman = null)
    {
        email = ValidateEmail(email);
        string address = StealthCloudApiClient.ValidateServerUrl(server).AbsoluteUri.TrimEnd('/');
        using var api = new StealthCloudApiClient(address);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(TimeSpan.FromSeconds(30));
        var health = await api.HealthAsync(bounded.Token);
        if (!health.Ok || health.Service != "stealth-cloud-sync")
            throw new InvalidOperationException("无法确认 Stealth 账号服务，请检查服务地址。");
        if (health.AccountProtocol is 0 or 1 && !CloudSyncConfig.IsOfficialService(address))
            throw new NotSupportedException("此服务器尚未支持验证码登录。已有账号可用旧版登录。");
        if (health.AccountProtocol != 2 || health.PartBytes != StealthCloudApiClient.PartBytes)
            throw new InvalidOperationException("账号服务版本不兼容，请检查更新。");
        if (!health.EmailLogin) throw new InvalidOperationException("暂时无法发送验证码。可继续在本机使用，稍后再登录。");
        string? verification = null;
        if (health.HumanVerification)
        {
            if (verifyHuman == null) throw new InvalidOperationException("请在登录窗口完成安全验证。");
            // Never follow a service-provided verification URL. Use the same HTTPS origin and
            // path prefix that the user chose, without any email or credential in the URL.
            var target = new Uri(StealthCloudApiClient.ValidateServerUrl(address), "account/check/desktop");
            verification = await verifyHuman(target,ct);
            if (string.IsNullOrWhiteSpace(verification) || verification.Length > 2048 || verification.Any(char.IsWhiteSpace))
                throw new InvalidOperationException("安全验证未完成，请重试。");
        }
        ct.ThrowIfCancellationRequested();
        using var delivery = CancellationTokenSource.CreateLinkedTokenSource(ct);
        delivery.CancelAfter(TimeSpan.FromSeconds(30));
        EmailChallenge code;
        try { code = await api.SendCodeAsync(email,verification,delivery.Token); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.ServiceUnavailable && health.EmailTest)
        {
            throw new InvalidOperationException("邮件服务仍在测试，目前仅向测试邮箱发送验证码。可继续在本机使用。");
        }
        if (string.IsNullOrEmpty(code.ChallengeId) || code.ChallengeId.Length > 100 || code.ResendSeconds is < 1 or > 300 ||
            code.ExpiresSeconds < code.ResendSeconds || code.ExpiresSeconds > 3600)
            throw new InvalidOperationException("验证码请求无效，请重试。");
        return new(email,address,code,health);
    }

    internal async Task<CloudSyncConfig> VerifyMailboxAsync(SignInChallenge challenge, string code, CancellationToken ct)
    {
        if (code.Length != 6 || !code.All(char.IsAsciiDigit)) throw new ArgumentException("请输入六位数字验证码。");
        if (_vault.IsDecoyMode || (_vault.HasVault && !_vault.IsUnlocked))
            throw new OperationCanceledException();
        long epoch = _vault.CollectionEpoch;
        var old = _vault.CloudProfileIdentityForSession(epoch) is { } owner ? _store.Load(owner).Config : null;
        var cfg = new CloudSyncConfig
        {
            ServerUrl = challenge.Server, Protocol = 2, AutoSync = false, SyncEnabled = false,
            Storage = challenge.Health.Storage, MaxBlobBytes = challenge.Health.MaxBlobBytes
        };
        if (old?.Email == challenge.Email && old.EffectiveServerUrl == challenge.Server)
        {
            cfg.DeviceId = old.DeviceId;
            cfg.DeviceName = old.DeviceName;
        }
        using var api = new StealthCloudApiClient(cfg);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(TimeSpan.FromSeconds(30));
        var verified = await api.VerifyCodeAsync(challenge,code,cfg.DeviceId,cfg.DeviceName,bounded.Token);
        ct.ThrowIfCancellationRequested();
        if (epoch != _vault.CollectionEpoch) throw new OperationCanceledException();
        if (verified.Email != challenge.Email || string.IsNullOrWhiteSpace(verified.SessionId) ||
            string.IsNullOrWhiteSpace(verified.UserId) || string.IsNullOrWhiteSpace(verified.AccessToken) ||
            verified.ExpiresAtUtc <= DateTime.UtcNow || verified.Revision < 0 ||
            (verified.Bound && (verified.KdfSaltHex is not { Length:32 } || !verified.KdfSaltHex.All(Uri.IsHexDigit) ||
                verified.KdfIterations is < 100000 or > 2000000)))
            throw new InvalidDataException("账号响应不完整。");
        cfg.Email = verified.Email;
        cfg.SessionId = verified.SessionId;
        cfg.AccessToken = verified.AccessToken;
        cfg.UserId = verified.UserId;
        cfg.TokenExpiresUtc = verified.ExpiresAtUtc;
        cfg.NeedsMigration = verified.NeedsMigration;
        cfg.VaultBound = verified.Bound;
        cfg.VaultSalt = verified.KdfSaltHex;
        cfg.VaultIterations = verified.KdfIterations;
        cfg.RemoteRevision = verified.Revision;
        return cfg;
    }

    internal static async Task AbandonLoginAsync(CloudSyncConfig config)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var api = new StealthCloudApiClient(config);
            await api.LogoutAsync(timeout.Token);
        }
        catch { /* An unsaved login cannot be reused locally. */ }
    }

    internal bool MatchesLocalVault(CloudSyncConfig cfg) =>
        !cfg.VaultBound || _vault.MatchesCloudSalt(cfg.VaultSalt, cfg.VaultIterations);

    private void DetectInterruptedRotation(CloudSyncConfig cfg)
    {
        // A process can stop after publishing the local password but before saving
        // the cloud retry flag. Never auto-upload with an unrelated encryption key.
        if (cfg is { Protocol:2, IsSignedIn:true, SyncEnabled:true, VaultBound:true } && !MatchesLocalVault(cfg))
            cfg.PasswordPending = true;
    }

    internal bool CanResumeRotation(CloudSyncConfig incoming)
    {
        var active = CurrentAccount();
        return active.PasswordPending && active.UserId == incoming.UserId && active.Email == incoming.Email &&
            active.EffectiveServerUrl == incoming.EffectiveServerUrl && active.VaultIterations == incoming.VaultIterations &&
            active.VaultSalt.Equals(incoming.VaultSalt,StringComparison.OrdinalIgnoreCase);
    }

    internal CloudSyncConfig CurrentAccount()
    {
        RequireMainSession();
        var config = _store.Load(_vault.GetWebsiteAccountIdentity()).Config;
        DetectInterruptedRotation(config);
        return config;
    }

    // Login persists no plaintext or vault secret and never starts a transfer.
    // A previously confirmed choice is retained only for the same server, owner and account.
    internal async Task AttachAccountAsync(CloudSyncConfig cfg, CancellationToken ct)
    {
        long epoch = RequireMainSession();
        if (!cfg.IsSignedIn || cfg.Protocol != 2) throw new InvalidOperationException("账号登录无效。");
        CancelAutoSync();
        await _syncLock.WaitAsync(ct);
        try
        {
            EnsureOwner(epoch);
            var identity = _vault.GetWebsiteAccountIdentity();
            var old = _store.Load(identity);
            bool pending = CanResumeRotation(cfg);
            bool same = pending || cfg.UserId == old.Config.UserId && cfg.Email == old.Config.Email &&
                cfg.EffectiveServerUrl == old.Config.EffectiveServerUrl && MatchesLocalVault(cfg);
            cfg.PasswordPending = pending;
            if (cfg.NeedsMigration || same && old.Config.SyncEnabled && !pending)
            {
                await GrantLocalVaultAsync(cfg, false, ct);
                EnsureOwner(epoch);
            }
            cfg.SyncEnabled = same && old.Config.SyncEnabled;
            cfg.SyncBookmarks = !same || old.Config.SyncBookmarks;
            cfg.SyncMediaVault = !same || old.Config.SyncMediaVault;
            cfg.AutoSync = same ? old.Config.AutoSync : true;
            var state = same ? old.State.Clone() : new CloudSyncState();
            state.SessionRevoked = false;
            if (!state.Conflict) state.LastError = "";
            state.LastSummary = "";
            ct.ThrowIfCancellationRequested();
            _store.Save(new() { LocalVaultIdentity = identity,Config = cfg,State = state,Baseline = same ? old.Baseline : null });
        }
        finally { _syncLock.Release(); StateChanged?.Invoke(); }
    }

    private void EnsureOwner(long epoch)
    {
        if (!_vault.IsCloudSyncSessionValid(epoch)) throw new OperationCanceledException("保险箱已锁定。");
    }

    private async Task GrantLocalVaultAsync(CloudSyncConfig cfg, bool bind, CancellationToken ct)
    {
        var material = _vault.CopyUnlockedCloudKeyMaterial();
        try
        {
            if (!MatchesLocalVault(cfg)) throw new InvalidOperationException("两套保险箱不同，请单独恢复云端保险箱。");
            using var api = new StealthCloudApiClient(cfg);
            await api.AuthorizeVaultAsync(cfg,CloudSyncCrypto.DeriveAuthHashHex(material.MasterKeyCopy,cfg.Email),
                material.RealSaltHex,material.Iterations,bind,ct);
        }
        finally { CryptographicOperations.ZeroMemory(material.MasterKeyCopy); }
    }

    internal SyncEstimate Estimate(long limit) => _vault.CloudEstimate(limit);

    internal async Task ConfirmScopeAsync(bool auto, bool media, CancellationToken ct, bool bookmarks = true)
    {
        if (!bookmarks && !media) throw new InvalidOperationException("请至少选择一类同步内容。");
        long epoch = RequireMainSession();
        CancelAutoSync();
        await _syncLock.WaitAsync(ct);
        try
        {
            EnsureOwner(epoch);
            var profile = _store.Load(_vault.GetWebsiteAccountIdentity());
            var cfg = profile.Config;
            if (!cfg.IsSignedIn || profile.State.SessionRevoked) throw new InvalidOperationException("请重新登录。");
            DetectInterruptedRotation(cfg);
            if (cfg.PasswordPending) throw new InvalidOperationException("请先完成主密码更新。");
            if (cfg.Protocol == 2)
            {
                using var api = new StealthCloudApiClient(cfg);
                var health = await api.HealthAsync(ct);
                if (health.AccountProtocol != 2) throw new NotSupportedException("当前服务器版本过低。");
                cfg.MaxBlobBytes = health.MaxBlobBytes;
                cfg.Storage = health.Storage;
                var estimate = media ? await Task.Run(() => Estimate(cfg.MaxBlobBytes), ct) : null;
                if (estimate is { TooLarge: > 0 })
                    throw new InvalidOperationException("部分文件超出服务器限制，请先关闭媒体同步。");
                if (!cfg.SyncEnabled && !cfg.VaultBound)
                {
                    // Only an empty, unbound vault has no existing parts to reuse.
                    // Never prevent downloading a bound backup after a quota cut.
                    var overview = await api.GetOverviewAsync(ct);
                    if (overview.UserId != cfg.UserId) throw new InvalidDataException("账号身份不匹配。");
                    if (overview.Usage is { TotalBytes: 0, LimitBytes: long limit } &&
                        (limit == 0 || estimate?.Bytes >= limit))
                        throw new InvalidOperationException("当前额度不足以完成首次同步。请调整同步范围或联系管理员增加额度。");
                }
                EnsureOwner(epoch);
                if (!cfg.SyncEnabled) await GrantLocalVaultAsync(cfg,true,ct);
            }
            ct.ThrowIfCancellationRequested();
            EnsureOwner(epoch);
            if (cfg.SyncMediaVault != media || cfg.SyncBookmarks != bookmarks)
            {
                // Reconcile newly enabled data even if the account revision did not change.
                profile.State.LastSyncedCatalogSha256 = "";
                profile.State.ScopeChanged = true;
            }
            cfg.SyncEnabled = true;
            cfg.SyncBookmarks = bookmarks;
            cfg.AutoSync = auto;
            cfg.SyncMediaVault = media;
            _store.Save(profile);
        }
        finally { _syncLock.Release(); StateChanged?.Invoke(); }
    }

    internal async Task<byte[]?> PreparePasswordChangeAsync(CancellationToken ct)
    {
        long epoch = RequireMainSession();
        CancelAutoSync();
        await _syncLock.WaitAsync(ct);
        try
        {
            EnsureOwner(epoch);
            var profile = _store.Load(_vault.GetWebsiteAccountIdentity());
            var config = profile.Config;
            if (!config.IsSignedIn || !config.SyncEnabled) return null;
            DetectInterruptedRotation(config);
            if (profile.State.SessionRevoked || config.TokenExpiresUtc <= DateTime.UtcNow)
                throw new InvalidOperationException("请先重新登录，或退出账号后仅修改本机主密码。");
            if (config.PasswordPending) throw new InvalidOperationException("请先在账号页完成上一次主密码更新。");
            if (profile.State.Conflict) throw new InvalidOperationException("请先在账号页解决同步冲突。");
            if (!config.SyncBookmarks && profile.State.RemoteBookmarks)
                throw new InvalidOperationException("云端仍有收藏夹或网站组。请先开启对应同步并完成一次同步，或退出账号后仅修改本机主密码。");
            if (!config.SyncMediaVault && (profile.State.RemoteMedia || profile.Baseline?.HasMediaData == true))
                throw new InvalidOperationException("云端保留了媒体。请先开启媒体同步并完成一次同步，或退出账号后仅修改本机主密码。");
            if (profile.State.ScopeChanged) throw new InvalidOperationException("请先完成同步范围更改。");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                using var api = new StealthCloudApiClient(config);
                var overview = await api.GetOverviewAsync(timeout.Token);
                if (overview.Revision != profile.State.LastSyncedRevision)
                    throw new InvalidOperationException("其他设备有更新，请先在账号页同步后再修改主密码。");
                if (config.SyncMediaVault && overview.MaxBlobBytes > 0 &&
                    (await Task.Run(() => Estimate(overview.MaxBlobBytes), ct)).TooLarge > 0)
                    throw new InvalidOperationException("部分媒体超出服务限制，无法安全更新云端主密码。请先处理超限文件。");
            }
            catch (HttpRequestException ex) when (config.Protocol == 2 && ex.StatusCode == null) { }
            catch (OperationCanceledException) when (config.Protocol == 2 && !ct.IsCancellationRequested) { }
            catch (UnauthorizedAccessException)
            {
                MarkSessionRevoked(profile);
                throw new InvalidOperationException("请先重新登录，或退出账号后仅修改本机主密码。");
            }
            ct.ThrowIfCancellationRequested();
            EnsureOwner(epoch);
            return _vault.CopyUnlockedCloudKeyMaterial().MasterKeyCopy;
        }
        finally { _syncLock.Release(); }
    }

    internal async Task RenameDeviceAsync(string name, CancellationToken ct)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 64 || name.Any(char.IsControl)) throw new ArgumentException("请输入 1 至 64 个字符的名称。");
        long epoch = RequireMainSession();
        await _syncLock.WaitAsync(ct);
        try
        {
            EnsureOwner(epoch);
            var current = _store.Load(_vault.GetWebsiteAccountIdentity());
            if (current.Config.Protocol != 2) throw new NotSupportedException("请先升级此账号。");
            using var api = new StealthCloudApiClient(current.Config);
            await api.RenameDeviceAsync(name,ct);
            EnsureOwner(epoch);
            current.Config.DeviceName = name;
            _store.Save(current);
        }
        finally { _syncLock.Release(); StateChanged?.Invoke(); }
    }

    internal static string UserMessage(Exception ex) => ex switch
    {
        OperationCanceledException => "操作已停止或连接超时，请稍后重试。",
        UnauthorizedAccessException => "登录已失效，请重新登录。",
        HttpRequestException {StatusCode:HttpStatusCode.TooManyRequests} => "请求过于频繁，请稍后重试。",
        HttpRequestException {StatusCode:HttpStatusCode.Conflict} => "云端有更新，请重新同步。",
        HttpRequestException {StatusCode:HttpStatusCode.Forbidden} => "保险箱验证失败，请检查原主密码。",
        HttpRequestException {StatusCode:HttpStatusCode.RequestEntityTooLarge} => "文件超过服务器限制，请调整同步范围。",
        HttpRequestException {StatusCode:HttpStatusCode.InsufficientStorage} => "云空间不足，已有资料已保留。请调整同步范围或联系管理员增加额度。",
        HttpRequestException {StatusCode:HttpStatusCode.ServiceUnavailable} => "服务暂不可用，请稍后重试。",
        HttpRequestException {StatusCode:HttpStatusCode.BadRequest} => "请求未被接受，请检查输入后重试。",
        HttpRequestException => "无法连接到服务器，请检查网络后重试。",
        CryptographicException or InvalidDataException => "加密资料验证失败，已保留现有文件。",
        ArgumentException or InvalidOperationException or NotSupportedException => ex.Message,
        IOException => "无法写入文件，请检查可用空间或文件占用。",
        _ => "操作未完成，请稍后重试。"
    };
}
