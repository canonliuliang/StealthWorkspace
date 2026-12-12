using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace StealthWorkspace.Services.CloudSync;

public sealed partial class CloudSyncService
{
    private static readonly Lazy<CloudSyncService> Shared = new(() => new CloudSyncService(VaultService.Instance, SettingsService.Instance));
    public static CloudSyncService Instance => Shared.Value;

    private readonly VaultService _vault;
    private readonly SettingsService? _settings;
    private readonly CloudSyncProfileStore _store;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly object _debounceGate = new();
    private CancellationTokenSource? _autoSyncDebounce;
    private CancellationTokenSource? _activeAutoSyncCts;

    public event Action? StateChanged;
    public bool IsSyncing => _syncLock.CurrentCount == 0;

    internal CloudSyncService(VaultService vault, SettingsService? settings = null, string? dataRootOverride = null)
    {
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _settings = settings;
        _store = new CloudSyncProfileStore(vault, dataRootOverride ?? vault.GetVaultRootPath());
        _vault.Locked += CancelAutoSync;
    }

    public (CloudAccountDisplay Config, CloudSyncState State) LoadProfile()
    {
        long epoch = _vault.CollectionEpoch;
        if (_vault.CloudProfileIdentityForSession(epoch) is { } identity)
        {
            var profile = _store.Load(identity);
            if (_vault.IsCloudSyncSessionValid(epoch))
            {
                try { DetectInterruptedRotation(profile.Config); }
                catch (InvalidOperationException) when (!_vault.IsCloudSyncSessionValid(epoch)) { return (new(false, "", "", "", false), new()); }
                if (!_vault.IsCloudSyncSessionValid(epoch)) return (new(false, "", "", "", false), new());
                var view = profile.State.Clone();
                if (profile.Config.IsSignedIn && profile.Config.TokenExpiresUtc <= DateTime.UtcNow)
                    view.SessionRevoked = true;
                return (profile.Config.Display(),view);
            }
        }
        return (new(false, "", "", "", false), new());
    }

    private long RequireMainSession()
    {
        long epoch = _vault.CollectionEpoch;
        if (!_vault.IsCloudSyncSessionValid(epoch)) throw new InvalidOperationException("请先解锁主保险箱。");
        return epoch;
    }

    public void ClearHistory() => UpdateProfile(profile => profile.State.History.Clear());

    private void UpdateProfile(Action<CloudSyncPersistedProfile> change)
    {
        long epoch = RequireMainSession();
        if (!_syncLock.Wait(0)) throw new InvalidOperationException("请等待同步完成。");
        try
        {
            EnsureOwner(epoch);
            var current = _store.Load(_vault.GetWebsiteAccountIdentity());
            change(current);
            EnsureOwner(epoch);
            _store.Save(current);
        }
        finally { _syncLock.Release(); StateChanged?.Invoke(); }
    }

    public async Task<CloudSyncOverview> GetOverviewAsync(CancellationToken ct = default)
    {
        long epoch = RequireMainSession();
        var persisted = _store.Load(_vault.GetWebsiteAccountIdentity());
        if (!persisted.Config.IsSignedIn)
            throw new InvalidOperationException("尚未登录云端同步账号。");

        using var api = new StealthCloudApiClient(persisted.Config);
        try
        {
            CloudSyncOverview overview = await api.GetOverviewAsync(ct);
            if (!_vault.IsCloudSyncSessionValid(epoch)) throw new OperationCanceledException("保险箱会话已改变。");
            if (_store.Load(persisted.LocalVaultIdentity).Config.SessionId != persisted.Config.SessionId)
                throw new OperationCanceledException("设备登录状态已改变。");
            return overview;
        }
        catch (UnauthorizedAccessException ex)
        {
            await RecordExpiredSessionAsync(epoch,persisted);
            throw new UnauthorizedAccessException("当前设备登录已失效或已在其他设备下线，请重新登录云端同步。", ex);
        }
    }

    public async Task<bool> RevokeDeviceSessionAsync(string sessionId, CancellationToken ct = default)
    {
        long epoch = RequireMainSession();
        var persisted = _store.Load(_vault.GetWebsiteAccountIdentity());
        if (!persisted.Config.IsSignedIn)
            throw new InvalidOperationException("尚未登录云端同步账号。");

        using var api = new StealthCloudApiClient(persisted.Config);
        try
        {
            bool revokedCurrent = await api.RevokeSessionAsync(sessionId, ct);
            if (revokedCurrent)
            {
                CancelAutoSync();
                await _syncLock.WaitAsync();
                try
                {
                    EnsureOwner(epoch);
                    if (_store.Load(persisted.LocalVaultIdentity).Config.SessionId == persisted.Config.SessionId)
                        _store.Clear(persisted.LocalVaultIdentity);
                }
                finally { _syncLock.Release(); StateChanged?.Invoke(); }
            }
            return revokedCurrent;
        }
        catch (UnauthorizedAccessException ex)
        {
            await RecordExpiredSessionAsync(epoch,persisted);
            throw new UnauthorizedAccessException("当前设备登录已失效或已在其他设备下线，请重新登录云端同步。", ex);
        }
    }

    public async Task<int> RevokeOtherDeviceSessionsAsync(CancellationToken ct = default)
    {
        long epoch = RequireMainSession();
        var persisted = _store.Load(_vault.GetWebsiteAccountIdentity());
        if (!persisted.Config.IsSignedIn)
            throw new InvalidOperationException("尚未登录云端同步账号。");

        using var api = new StealthCloudApiClient(persisted.Config);
        try
        {
            return await api.RevokeOtherSessionsAsync(ct);
        }
        catch (UnauthorizedAccessException ex)
        {
            await RecordExpiredSessionAsync(epoch,persisted);
            throw new UnauthorizedAccessException("当前设备登录已失效或已在其他设备下线，请重新登录云端同步。", ex);
        }
    }

    public void UpdatePreferences(bool autoSync, bool syncMediaVault)
    {
        if (!autoSync) CancelAutoSync();
        UpdateProfile(current =>
        {
            if (current.Config.Protocol == 2) throw new InvalidOperationException("请在账号页确认同步范围。");
            current.Config.AutoSync = autoSync;
            current.Config.SyncMediaVault = syncMediaVault;
        });
    }

    public void CancelAutoSync()
    {
        lock (_debounceGate)
        {
            _autoSyncDebounce?.Cancel();
            _autoSyncDebounce = null;
            _activeAutoSyncCts?.Cancel();
        }
    }

    // Do not read DPAPI storage on a catalog mutation thread. An edit arriving during
    // a transfer queues one more check instead of interrupting a committed upload.
    public void ScheduleAutoSync(int delayMs = 4000)
    {
        if (SmokeTest.Enabled || !_vault.IsUnlocked || _vault.IsDecoyMode) return;
        long epoch = _vault.CollectionEpoch;
        var delay = new CancellationTokenSource();
        lock (_debounceGate)
        {
            _autoSyncDebounce?.Cancel();
            _autoSyncDebounce = delay;
        }
        _ = Task.Run(async () =>
        {
            using var active = new CancellationTokenSource();
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs,delay.Token);
                await _syncLock.WaitAsync(delay.Token);
                try
                {
                    lock (_debounceGate)
                    {
                        if (_autoSyncDebounce != delay || delay.IsCancellationRequested) return;
                        _autoSyncDebounce = null;
                        _activeAutoSyncCts = active;
                    }
                }
                finally { _syncLock.Release(); }
                if (!_vault.IsCloudSyncSessionValid(epoch)) return;
                var (cfg,state) = LoadProfile();
                if (!cfg.IsSignedIn || !cfg.SyncEnabled || cfg.PasswordPending || !cfg.AutoSync || state.SessionRevoked || state.Conflict) return;
                await SyncAsync(CloudSyncMode.SmartMerge,null,active.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { AppLog.Warn("后台自动同步未完成：" + ex.GetType().Name); }
            finally
            {
                lock (_debounceGate)
                {
                    if (_autoSyncDebounce == delay) _autoSyncDebounce = null;
                    if (_activeAutoSyncCts == active) _activeAutoSyncCts = null;
                }
                delay.Dispose();
            }
        });
    }

    public async Task<CloudSyncResult> RegisterAndSyncAsync(
        string email,
        string? serverUrl = null,
        IProgress<CloudSyncProgress>? progress = null,
        CancellationToken ct = default)
    {
        string normalizedEmail = ValidateEmail(email);
        string effectiveUrl = string.IsNullOrWhiteSpace(serverUrl) ? CloudSyncConfig.LegacyServerUrl : serverUrl.Trim();
        var (masterKey, realSaltHex, iterations, localIdentity) = _vault.CopyUnlockedCloudKeyMaterial();
        try
        {
            progress?.Report(new CloudSyncProgress("正在派生零知识云端鉴权密钥…", 0.05));
            string authHash = CloudSyncCrypto.DeriveAuthHashHex(masterKey, normalizedEmail);
            var existingProfile = _store.Load(localIdentity);
            string deviceId = string.IsNullOrWhiteSpace(existingProfile.Config.DeviceId) ? Guid.NewGuid().ToString("N") : existingProfile.Config.DeviceId;
            string deviceName = string.IsNullOrWhiteSpace(existingProfile.Config.DeviceName) ? Environment.MachineName : existingProfile.Config.DeviceName;

            using var api = new StealthCloudApiClient(effectiveUrl);
            progress?.Report(new CloudSyncProgress("正在注册云端同步账号…", 0.12));
            CloudAuthResult auth = await api.RegisterAsync(normalizedEmail, realSaltHex, iterations, authHash, deviceId, deviceName, ct);

            var profile = new CloudSyncPersistedProfile
            {
                LocalVaultIdentity = localIdentity,
                Config = new CloudSyncConfig
                {
                    ServerUrl = effectiveUrl,
                    Email = auth.Email,
                    UserId = auth.UserId,
                    SessionId = auth.SessionId ?? string.Empty,
                    AccessToken = auth.AccessToken,
                    TokenExpiresUtc = auth.ExpiresAtUtc,
                    AutoSync = true,
                    SyncMediaVault = true,
                    DeviceId = deviceId,
                    DeviceName = deviceName
                },
                State = new CloudSyncState()
            };
            _store.Save(profile);
            StateChanged?.Invoke();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
        }

        return await SyncAsync(CloudSyncMode.SmartMerge, progress, ct);
    }

    /// <summary>
    /// Signs into an existing Stealth Cloud account on an already-unlocked device with the same vault
    /// and immediately runs smart two-way sync.
    /// </summary>
    public async Task<CloudSyncResult> LoginAndSyncAsync(
        string email,
        string? serverUrl = null,
        IProgress<CloudSyncProgress>? progress = null,
        CancellationToken ct = default)
    {
        long epoch = RequireMainSession();
        CancelAutoSync();
        await _syncLock.WaitAsync(ct);
        try
        {
            EnsureOwner(epoch);
            await LoginLegacyUnderLockAsync(epoch,email,serverUrl,progress,ct);
            return await SyncUnderLockAsync(epoch,CloudSyncMode.SmartMerge,progress,ct,null);
        }
        finally { _syncLock.Release(); StateChanged?.Invoke(); }
    }

    private async Task LoginLegacyUnderLockAsync(long epoch, string email, string? serverUrl,
        IProgress<CloudSyncProgress>? progress, CancellationToken ct)
    {
        string normalizedEmail = ValidateEmail(email);
        string effectiveUrl = string.IsNullOrWhiteSpace(serverUrl) ? CloudSyncConfig.LegacyServerUrl : serverUrl.Trim();
        var (masterKey, realSaltHex, iterations, localIdentity) = _vault.CopyUnlockedCloudKeyMaterial();
        try
        {
            using var api = new StealthCloudApiClient(effectiveUrl);
            progress?.Report(new CloudSyncProgress("正在校验云端账号密钥参数…", 0.05));
            CloudKdfParams kdf = await api.GetKdfParamsAsync(normalizedEmail, ct);
            EnsureOwner(epoch);
            if (!string.Equals(kdf.KdfSaltHex, realSaltHex, StringComparison.OrdinalIgnoreCase) || iterations != kdf.KdfIterations)
            {
                throw new InvalidOperationException(
                    "此账号与本机保险箱不匹配。请检查邮箱，或在连接旧版账号时选择「单独恢复」。");
            }

            string authHash = CloudSyncCrypto.DeriveAuthHashHex(masterKey, normalizedEmail);
            var existingProfile = _store.Load(localIdentity);
            string deviceId = string.IsNullOrWhiteSpace(existingProfile.Config.DeviceId) ? Guid.NewGuid().ToString("N") : existingProfile.Config.DeviceId;
            string deviceName = string.IsNullOrWhiteSpace(existingProfile.Config.DeviceName) ? Environment.MachineName : existingProfile.Config.DeviceName;

            progress?.Report(new CloudSyncProgress("正在登录云端同步账号…", 0.12));
            CloudAuthResult auth = await api.LoginAsync(normalizedEmail, authHash, deviceId, deviceName, ct);

            ct.ThrowIfCancellationRequested();
            EnsureOwner(epoch);
            bool same = existingProfile.Config.Protocol == 1 && existingProfile.Config.UserId == auth.UserId &&
                existingProfile.Config.Email == auth.Email && existingProfile.Config.EffectiveServerUrl == effectiveUrl.TrimEnd('/');
            var restoredState = same ? existingProfile.State.Clone() : new CloudSyncState();
            if (same && !existingProfile.Config.SyncMediaVault) restoredState.ScopeChanged = true;
            restoredState.SessionRevoked = false;
            restoredState.LastError = string.Empty;
            var profile = new CloudSyncPersistedProfile
            {
                LocalVaultIdentity = localIdentity,
                Config = new CloudSyncConfig
                {
                    ServerUrl = effectiveUrl,
                    Email = auth.Email,
                    UserId = auth.UserId,
                    SessionId = auth.SessionId ?? string.Empty,
                    AccessToken = auth.AccessToken,
                    TokenExpiresUtc = auth.ExpiresAtUtc,
                    AutoSync = true,
                    SyncMediaVault = true,
                    DeviceId = deviceId,
                    DeviceName = deviceName
                },
                State = restoredState,
                Baseline = same ? existingProfile.Baseline : null
            };
            _store.Save(profile);
            StateChanged?.Invoke();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
        }

    }

    /// <summary>
    /// Brand-new device restore: takes ONLY email + original vault master password,
    /// authenticates via zero-knowledge HKDF AuthHash, downloads & verifies encrypted catalog + media,
    /// and leaves uploads disabled until this device confirms the sync scope.
    /// </summary>
    public async Task<CloudSyncResult> LoginAndRestoreNewDeviceAsync(
        string email,
        string masterPassword,
        string? serverUrl = null,
        IProgress<CloudSyncProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await RestoreCoreAsync(email, masterPassword, serverUrl, progress, ct, null);
    }

    internal Task<CloudSyncResult> RestoreAccountAsync(CloudSyncConfig config, string password, IProgress<CloudSyncProgress>? progress, CancellationToken ct)
        => RestoreCoreAsync(config.Email, password, config.ServerUrl, progress, ct, config);

    private async Task<CloudSyncResult> RestoreCoreAsync(string email, string masterPassword, string? serverUrl,
        IProgress<CloudSyncProgress>? progress, CancellationToken ct, CloudSyncConfig? account)
    {
        _vault.EnsureRestoreTargetHasNoCatalog();
        string normalizedEmail = ValidateEmail(email);
        if (string.IsNullOrEmpty(masterPassword))
            throw new ArgumentException("请输入原保险箱主密码。");
        string effectiveUrl = string.IsNullOrWhiteSpace(serverUrl) ? CloudSyncConfig.LegacyServerUrl : serverUrl.Trim();

        if (!await _syncLock.WaitAsync(0, ct))
            throw new InvalidOperationException("已有云端同步任务正在进行，请稍候。");

        string? stageDir = null;
        byte[]? masterKey = null;
        byte[]? syncKey = null;
        try
        {
            using var api = account == null ? new StealthCloudApiClient(effectiveUrl) : new StealthCloudApiClient(account);
            progress?.Report(new CloudSyncProgress("正在检查云端保险箱…", 0.06));
            CloudKdfParams kdf = account == null ? await api.GetKdfParamsAsync(normalizedEmail, ct)
                : new CloudKdfParams(account.VaultSalt, account.VaultIterations);

            progress?.Report(new CloudSyncProgress("正在本机派生主密钥与零知识同步密钥…", 0.12));
            byte[] saltBytes = Convert.FromHexString(kdf.KdfSaltHex);
            masterKey = await Task.Run(() => CryptoService.DeriveKey(masterPassword, saltBytes, kdf.KdfIterations), ct);
            string authHash = CloudSyncCrypto.DeriveAuthHashHex(masterKey, normalizedEmail);
            syncKey = CloudSyncCrypto.DeriveSyncKey(masterKey, normalizedEmail);

            string deviceId = Guid.NewGuid().ToString("N");
            string deviceName = Environment.MachineName;
            progress?.Report(new CloudSyncProgress("正在登录云端账号…", 0.18));
            CloudAuthResult? auth = null;
            if (account != null)
                await api.AuthorizeVaultAsync(account, authHash, kdf.KdfSaltHex, kdf.KdfIterations, false, ct);
            else
            {
                auth = await api.LoginAsync(normalizedEmail, authHash, deviceId, deviceName, ct);
                api.SetAccessToken(auth.AccessToken);
            }

            progress?.Report(new CloudSyncProgress("正在拉取加密清单与保险箱目录…", 0.24));
            byte[] manifestBytes = await api.GetManifestAsync(ct)
                ?? throw new InvalidDataException("该账号下尚未同步任何保险箱数据，请先在旧设备完成一次同步。");
            CloudSyncManifest manifest = CloudSyncCrypto.OpenManifest(manifestBytes, syncKey);
            if (account != null && manifest.Revision != api.ServerRevision)
                throw new InvalidDataException("云端版本与快照不一致。");
            if (manifest.SchemaVersion != 1)
                throw new InvalidDataException($"不支持的云端同步格式版本：{manifest.SchemaVersion}");

            byte[] catalogBytes = await api.GetCatalogAsync(ct)
                ?? throw new InvalidDataException("云端缺少加密目录文件。");
            string actualCatSha = Convert.ToHexString(SHA256.HashData(catalogBytes));
            if (catalogBytes.LongLength != manifest.CatalogLength || !string.Equals(actualCatSha, manifest.CatalogSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("云端加密目录完整性校验失败。");
            VaultCatalog remoteCatalog = CloudSyncCrypto.OpenCatalog(catalogBytes, syncKey);
            var opened = remoteCatalog.OpenWithKey(0, masterKey);
            if (!string.Equals(opened.RealSaltHex, kdf.KdfSaltHex, StringComparison.OrdinalIgnoreCase) || opened.Iterations != kdf.KdfIterations)
                throw new InvalidDataException("云端目录的密码参数与登录资料不符。");
            if (!manifest.IncludesMedia)
            {
                // Older bookmark-only snapshots included an index of media that was never uploaded.
                opened.Items = [];
                opened.DecoyItems = [];
                remoteCatalog = VaultCatalog.Pack(opened, remoteCatalog.WebsiteAccountIdentity);
            }
            SyncBaseline.Validate(opened,manifest.IncludesMedia);
            var expectedItems = VaultService.ValidateCloudMediaManifest(opened, manifest.Blobs);

            stageDir = Path.Combine(_vault.GetVaultRootPath(), ".cloud-restore-stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stageDir);

            long totalSize = Math.Max(1, manifest.Blobs.Sum(b => b.Length));
            RequireFreeSpace(stageDir, totalSize);
            long doneSize = 0;
            for (int i = 0; i < manifest.Blobs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                CloudSyncBlobEntry blob = manifest.Blobs[i];
                progress?.Report(new CloudSyncProgress($"正在下载加密媒体 ({i + 1}/{manifest.Blobs.Count})…", 0.28 + 0.62 * doneSize / totalSize));
                string path = Path.Combine(stageDir, blob.Name);
                string sha = await api.DownloadMediaAsync(
                    blob, path,
                    bytes =>
                    {
                        doneSize += bytes;
                        progress?.Report(new CloudSyncProgress($"正在下载加密媒体 ({i + 1}/{manifest.Blobs.Count})…", 0.28 + 0.62 * Math.Min(1.0, (double)doneSize / totalSize)));
                    }, ct);
                if (!string.Equals(sha, blob.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"云端加密媒体校验失败：{blob.Name}");
            }

            progress?.Report(new CloudSyncProgress("正在写入本地加密保险箱…", 0.94));
            var (restoredCount, localIdentity) = await _vault.RestoreFromCloudSyncAsync(remoteCatalog, stageDir, manifest.Blobs, ct, expectedItems);

            string restoreSummary = $"已从云端恢复（版本 #{manifest.Revision}，恢复 {restoredCount} 个加密媒体）。";
            var restoreState = new CloudSyncState
            {
                LastSyncedRevision = manifest.Revision,
                LastSyncedCatalogSha256 = ComputeCatalogFingerprint(remoteCatalog),
                LastSyncedUtc = DateTime.UtcNow,
                RemoteVaultIdentity = manifest.VaultIdentity,
                LastSummary = restoreSummary,
                RemoteMedia = manifest.IncludesMedia && manifest.Blobs.Count > 0,
                RemoteBookmarks = manifest.IncludesBookmarks && HasBookmarks(opened),
                LastKnownMediaCount = restoredCount
            };
            restoreState.AddHistory(new CloudSyncHistoryEntry
            {
                TimestampUtc = DateTime.UtcNow,
                Direction = "restore",
                Succeeded = true,
                Revision = manifest.Revision,
                DownloadedBlobs = restoredCount,
                DownloadedBytes = doneSize,
                TotalMediaItems = restoredCount,
                Summary = restoreSummary
            });

            if (account != null)
            {
                // Download consent does not imply permission to send subsequent changes.
                account.AutoSync = true;
                account.SyncEnabled = false;
                account.SyncMediaVault = manifest.IncludesMedia;
                account.SyncBookmarks = manifest.IncludesBookmarks;
            }
            var profile = new CloudSyncPersistedProfile
            {
                LocalVaultIdentity = localIdentity,
                Config = account ?? new CloudSyncConfig
                {
                    ServerUrl = effectiveUrl, Email = auth!.Email, UserId = auth.UserId,
                    SessionId = auth.SessionId ?? string.Empty, AccessToken = auth.AccessToken,
                    TokenExpiresUtc = auth.ExpiresAtUtc, AutoSync = true, SyncEnabled = false, SyncMediaVault = manifest.IncludesMedia,
                    DeviceId = deviceId, DeviceName = deviceName
                },
                State = restoreState,
                Baseline = SyncBaseline.Capture(opened,manifest.IncludesMedia,includeBookmarks:manifest.IncludesBookmarks)
            };
            _store.Save(profile);
            StateChanged?.Invoke();
            progress?.Report(new CloudSyncProgress("恢复完成，请用原主密码解锁。", 1.0));

            return new CloudSyncResult("restore", manifest.Revision, 0, restoredCount, 0, 0, doneSize, 0, restoredCount,
                $"已从云端恢复保险箱（版本 #{manifest.Revision}，共 {restoredCount} 个加密媒体）。");
        }
        finally
        {
            if (masterKey != null) CryptographicOperations.ZeroMemory(masterKey);
            if (syncKey != null) CryptographicOperations.ZeroMemory(syncKey);
            if (!string.IsNullOrEmpty(stageDir) && Directory.Exists(stageDir))
            {
                try { Directory.Delete(stageDir, recursive: true); } catch { }
            }
            _syncLock.Release();
        }
    }

    public async Task<CloudSyncResult> SyncAsync(
        CloudSyncMode mode = CloudSyncMode.SmartMerge,
        IProgress<CloudSyncProgress>? progress = null,
        CancellationToken ct = default)
    {
        long epoch = RequireMainSession();
        if (!await _syncLock.WaitAsync(0, ct))
            throw new InvalidOperationException("已有云端同步任务正在进行，请稍候。");
        try { return await SyncUnderLockAsync(epoch,mode,progress,ct,null); }
        finally { _syncLock.Release(); StateChanged?.Invoke(); }
    }

    private static void RequireFreeSpace(string path, long bytes)
    {
        if (Path.GetPathRoot(path) is { Length: 3 } root && new DriveInfo(root).AvailableFreeSpace < bytes)
            throw new IOException("本机没有足够空间恢复这些资料。");
    }

    private static bool HasBookmarks(VaultConfig value) => value.Bookmarks.Count > 0 || value.BookmarkFolders.Count > 0;

    private async Task<CloudSyncResult> SyncUnderLockAsync(long epoch, CloudSyncMode mode, IProgress<CloudSyncProgress>? progress,
        CancellationToken token, CloudRotation? rotation)
    {
        EnsureOwner(epoch);
        using var active = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = active.Token;

        var persisted = _store.Load(_vault.GetWebsiteAccountIdentity());
        CloudSyncConfig config = persisted.Config;
        if (!config.IsSignedIn) throw new InvalidOperationException("请登录 Stealth。");
        if (!config.SyncEnabled) throw new InvalidOperationException("请先确认同步范围。");
        DetectInterruptedRotation(config);
        if (config.PasswordPending && rotation == null) throw new InvalidOperationException("请先完成主密码更新。");

        _vault.Locked += active.Cancel;
        string? downloadStage = null;
        byte[]? masterKey = null;
        byte[]? syncKey = null;
        try
        {
            EnsureOwner(epoch);
            StateChanged?.Invoke();
            var material = _vault.CopyUnlockedCloudKeyMaterial();
            masterKey = material.MasterKeyCopy;
            if (material.LocalIdentity != persisted.LocalVaultIdentity) throw new OperationCanceledException("本机保险箱已改变。");
            syncKey = CloudSyncCrypto.DeriveSyncKey(masterKey, config.Email);

            using var api = new StealthCloudApiClient(config) { Rotation = rotation };
            progress?.Report(new CloudSyncProgress("正在连接云端并检查同步版本…", 0.05));

            var localSnapshot = await _vault.CaptureCloudSyncSnapshotAsync(config.SyncMediaVault, ct);
            if (config.Protocol == 2 && config.SyncMediaVault && config.MaxBlobBytes > 0 &&
                localSnapshot.Blobs.Any(b => b.Length > config.MaxBlobBytes))
            {
                var currentHealth = await api.HealthAsync(ct);
                config.MaxBlobBytes = currentHealth.MaxBlobBytes;
                config.Storage = currentHealth.Storage;
                if (config.MaxBlobBytes > 0 && localSnapshot.Blobs.Any(b => b.Length > config.MaxBlobBytes))
                    throw new InvalidOperationException("部分媒体超出服务限制，请调整同步范围。");
            }
            string prePullLocalFingerprint = ComputeCatalogFingerprint(localSnapshot.Catalog);
            byte[]? remoteManifestBytes = await api.GetManifestAsync(ct);
            CloudSyncManifest? remoteManifest = null;
            if (remoteManifestBytes != null)
            {
                try
                {
                    remoteManifest = CloudSyncCrypto.OpenManifest(remoteManifestBytes, syncKey);
                }
                catch (InvalidDataException ex) when (mode == CloudSyncMode.ForceUpload && ex.InnerException is AuthenticationTagMismatchException)
                {
                    // Expected right after master password rotation: old cloud manifest was sealed under the previous SyncKey.
                    remoteManifest = null;
                }
            }

            if (remoteManifest != null) persisted.State.RemoteMedia = remoteManifest.IncludesMedia && remoteManifest.Blobs.Count > 0;
            if (config.Protocol == 2 && remoteManifest != null && api.ServerRevision != remoteManifest.Revision)
                throw new InvalidDataException("云端快照版本不一致。");
            if (rotation != null && api.ServerRevision != persisted.State.LastSyncedRevision)
                throw new InvalidOperationException("云端有新资料，已保留旧版本，请先恢复。");
            if (mode != CloudSyncMode.ForceUpload && persisted.State.LastSyncedRevision > 0 &&
                (remoteManifest == null || remoteManifest.Revision < persisted.State.LastSyncedRevision ||
                 (!string.IsNullOrEmpty(persisted.State.RemoteVaultIdentity) &&
                  remoteManifest.VaultIdentity != persisted.State.RemoteVaultIdentity)))
                throw new InvalidDataException("云端快照的身份或版本与最近一次同步不一致，已保留本机数据。");
            var remoteBlobs = remoteManifest?.Blobs.ToDictionary(blob => blob.Name, StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, CloudSyncBlobEntry>(StringComparer.OrdinalIgnoreCase);
            if (mode != CloudSyncMode.ForceUpload && config.SyncMediaVault)
                foreach (var local in localSnapshot.Blobs)
                    if (remoteBlobs.TryGetValue(local.Name, out var remote) && (local.Length != remote.Length ||
                        !string.Equals(local.Sha256, remote.Sha256, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("同名媒体与云端密文不同，已保留本机文件。");

            int downloadedBlobs = 0;
            long downloadedBytes = 0;
            int uploadedBlobs = 0;
            long uploadedBytes = 0;
            int deletedRemoteBlobs = 0;

            VaultCatalog finalCatalog = localSnapshot.Catalog;
            int totalBookmarks = localSnapshot.BookmarkCount;
            int totalMediaItems = localSnapshot.MediaCount;
            bool needUpload = false;
            string direction;
            VaultConfig? remoteOpened = null;

            if (mode == CloudSyncMode.ForceDownload && remoteManifest == null)
                throw new InvalidOperationException("云端还没有可供恢复的资料。");
            // Step 1: Pull / Merge when remote exists and mode is not ForceUpload
            if (remoteManifest != null && mode != CloudSyncMode.ForceUpload)
            {
                bool remoteChanged = persisted.State.ScopeChanged || remoteManifest.Revision != persisted.State.LastSyncedRevision ||
                                     mode == CloudSyncMode.ForceDownload;
                if (remoteChanged)
                {
                    progress?.Report(new CloudSyncProgress($"发现云端版本 #{remoteManifest.Revision}，正在下载加密目录…", 0.15));
                    byte[] remoteCatalogBytes = await api.GetCatalogAsync(ct)
                        ?? throw new InvalidDataException("云端缺少加密目录文件，无法同步。");
                    string remoteCatHash = Convert.ToHexString(SHA256.HashData(remoteCatalogBytes));
                    if (remoteCatalogBytes.LongLength != remoteManifest.CatalogLength || !string.Equals(remoteCatHash, remoteManifest.CatalogSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("云端加密目录校验失败，数据可能已损坏。");

                    VaultCatalog remoteCatalog = CloudSyncCrypto.OpenCatalog(remoteCatalogBytes, syncKey);
                    if (!_vault.TryOpenRemoteCatalogForCurrentVault(remoteCatalog, out remoteOpened, out string openError) || remoteOpened == null)
                        throw new InvalidOperationException(openError);

                    bool mergeMedia = config.SyncMediaVault && remoteManifest.IncludesMedia;
                    bool mergeBookmarks = config.SyncBookmarks && remoteManifest.IncludesBookmarks;
                    persisted.State.RemoteBookmarks = remoteManifest.IncludesBookmarks && HasBookmarks(remoteOpened);
                    SyncBaseline.Validate(remoteOpened,mergeMedia);
                    var merged = mode == CloudSyncMode.ForceDownload ? remoteOpened :
                        await Task.Run(()=>SyncBaseline.Reconcile(
                            localSnapshot.Catalog.OpenWithKey(0,masterKey),remoteOpened,persisted.Baseline,mergeMedia,mergeBookmarks),ct);
                    var destinationFiles = mergeMedia
                        ? merged.Items.Concat(merged.DecoyItems).Select(x=>x.StoredFileName).ToHashSet(StringComparer.OrdinalIgnoreCase)
                        : null;
                    downloadStage = Path.Combine(localSnapshot.VaultRoot, ".cloud-pull-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(downloadStage);

                    var toDownload = new List<CloudSyncBlobEntry>();
                    Dictionary<string, StealthWorkspace.Models.VaultItem>? remoteItems = null;
                    if (config.SyncMediaVault && remoteManifest.IncludesMedia)
                    {
                        remoteItems = VaultService.ValidateCloudMediaManifest(remoteOpened, remoteManifest.Blobs);
                        foreach (CloudSyncBlobEntry blob in remoteManifest.Blobs)
                        {
                            if (destinationFiles!.Contains(blob.Name) && !localSnapshot.BlobPaths.ContainsKey(blob.Name))
                                toDownload.Add(blob);
                        }
                    }

                    long totalDownSize = Math.Max(1, toDownload.Sum(b => b.Length));
                    RequireFreeSpace(downloadStage, totalDownSize);
                    long doneDownSize = 0;
                    for (int i = 0; i < toDownload.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!_vault.IsCloudSyncSessionValid(localSnapshot.Epoch))
                            throw new OperationCanceledException("保险箱已锁定，同步已停止。");

                        CloudSyncBlobEntry blob = toDownload[i];
                        progress?.Report(new CloudSyncProgress($"正在下载加密媒体 ({i + 1}/{toDownload.Count})…", 0.2 + 0.35 * doneDownSize / totalDownSize));
                        string stagePath = Path.Combine(downloadStage, blob.Name);
                        string actualSha = await api.DownloadMediaAsync(
                            blob, stagePath,
                            bytes =>
                            {
                                doneDownSize += bytes;
                                progress?.Report(new CloudSyncProgress($"正在下载加密媒体 ({i + 1}/{toDownload.Count})…", 0.2 + 0.35 * Math.Min(1.0, (double)doneDownSize / totalDownSize)));
                            }, ct);
                        if (!string.Equals(actualSha, blob.Sha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"云端加密媒体校验失败：{blob.Name}");
                        using (var fs = File.OpenRead(stagePath))
                            CryptoService.ValidateItemHeader(remoteItems![blob.Name], CryptoService.ReadHeader(fs, fs.Length, ct));
                        downloadedBlobs++;
                        downloadedBytes += blob.Length;
                    }

                    progress?.Report(new CloudSyncProgress("正在合并选中的资料…", 0.58));
                    var applied = await _vault.ApplyCloudSyncCatalogAsync(
                        localSnapshot.Epoch, localSnapshot.Catalog, merged, downloadStage, toDownload, mergeMedia, mergeBookmarks, ct);
                    finalCatalog = applied.PackedCatalog;
                    totalBookmarks = applied.TotalBookmarks;
                    totalMediaItems = applied.TotalMediaItems;
                    if (mergeBookmarks) _settings?.ReloadPrivateBookmarksFromVault();

                    if (mode == CloudSyncMode.ForceDownload)
                    {
                        string pullSummary = $"已从云端覆盖同步（版本 #{remoteManifest.Revision}，下载 {downloadedBlobs} 个媒体，当前 {totalBookmarks} 条收藏 / {totalMediaItems} 个媒体）。";
                        var pullResult = new CloudSyncResult("download", remoteManifest.Revision, 0, downloadedBlobs, 0, 0, downloadedBytes, totalBookmarks, totalMediaItems, pullSummary);
                        persisted.Baseline = SyncBaseline.Capture(remoteOpened,mergeMedia,persisted.Baseline,mergeBookmarks);
                        SaveSyncSuccess(persisted, pullResult, ComputeCatalogFingerprint(finalCatalog), remoteManifest.VaultIdentity);
                        progress?.Report(new CloudSyncProgress("同步完成", 1.0));
                        return pullResult;
                    }

                    localSnapshot = await _vault.CaptureCloudSyncSnapshotAsync(config.SyncMediaVault, ct);
                    finalCatalog = localSnapshot.Catalog;
                    totalBookmarks = localSnapshot.BookmarkCount;
                    totalMediaItems = localSnapshot.MediaCount;

                    // Compare record contents, not randomized envelope bytes or just counts.
                    // Re-read the post-commit snapshot to include edits made during the pull.
                    var prior = SyncBaseline.Capture(remoteOpened,mergeMedia,includeBookmarks:mergeBookmarks);
                    var after = SyncBaseline.Capture(finalCatalog.OpenWithKey(0,masterKey),mergeMedia,persisted.Baseline,mergeBookmarks);
                    needUpload = !prior.SameAs(after,mergeMedia,mergeBookmarks) ||
                        config.SyncMediaVault && !remoteManifest.IncludesMedia || config.SyncBookmarks && !remoteManifest.IncludesBookmarks;

                    if (!needUpload)
                    {
                        string summary = $"已拉取云端更新（版本 #{remoteManifest.Revision}，下载 {downloadedBlobs} 个加密媒体，共 {totalBookmarks} 条收藏 / {totalMediaItems} 个媒体）。";
                        var downResult = new CloudSyncResult("download", remoteManifest.Revision, 0, downloadedBlobs, 0, 0, downloadedBytes, totalBookmarks, totalMediaItems, summary);
                        persisted.Baseline = after;
                        SaveSyncSuccess(persisted, downResult, ComputeCatalogFingerprint(finalCatalog), remoteManifest.VaultIdentity);
                        progress?.Report(new CloudSyncProgress("同步完成", 1.0));
                        return downResult;
                    }
                    direction = "merged";
                }
                else
                {
                    bool missingRemoteMedia = config.SyncMediaVault &&
                        localSnapshot.Blobs.Any(b => !remoteBlobs.ContainsKey(b.Name));
                    bool current = string.Equals(prePullLocalFingerprint, persisted.State.LastSyncedCatalogSha256,StringComparison.OrdinalIgnoreCase);
                    if (!current && (!config.SyncMediaVault || !config.SyncBookmarks) && persisted.Baseline != null)
                        current = persisted.Baseline.SameAs(SyncBaseline.Capture(finalCatalog.OpenWithKey(0,masterKey),
                            config.SyncMediaVault,includeBookmarks:config.SyncBookmarks),config.SyncMediaVault,config.SyncBookmarks);
                    if (current && !missingRemoteMedia && (!config.SyncBookmarks || remoteManifest.IncludesBookmarks)
                        && (!config.SyncMediaVault || remoteManifest.IncludesMedia))
                    {
                        string upToDate = $"云端与本机已是最新一致（版本 #{remoteManifest.Revision}，共 {totalBookmarks} 条收藏 / {totalMediaItems} 个媒体）。";
                        var noopResult = new CloudSyncResult("noop", remoteManifest.Revision, 0, 0, 0, 0, 0, totalBookmarks, totalMediaItems, upToDate);
                        persisted.Baseline ??= SyncBaseline.Capture(finalCatalog.OpenWithKey(0,masterKey),config.SyncMediaVault,
                            includeBookmarks:config.SyncBookmarks);
                        SaveSyncSuccess(persisted, noopResult, null, null);
                        progress?.Report(new CloudSyncProgress("已是最新", 1.0));
                        return noopResult;
                    }
                    needUpload = true;
                    direction = "upload";
                }
            }
            else
            {
                needUpload = true;
                direction = remoteManifest == null ? "initial-upload" : "force-upload";
            }

            // Step 2: Upload missing media blobs + sealed catalog + sealed manifest
            long newRevision = config.Protocol == 2 ? checked(api.ServerRevision + 1)
                : Math.Max(remoteManifest?.Revision ?? 0, persisted.State.LastSyncedRevision) + 1;
            if (config.Protocol == 2)
                foreach (var b in localSnapshot.Blobs)
                    if (remoteBlobs.TryGetValue(b.Name, out var prior) && string.Equals(prior.Sha256,b.Sha256,StringComparison.OrdinalIgnoreCase))
                        b.Parts = prior.Parts;
            string vaultIdentity = !string.IsNullOrWhiteSpace(remoteManifest?.VaultIdentity)
                ? remoteManifest.VaultIdentity
                : (!string.IsNullOrWhiteSpace(persisted.State.RemoteVaultIdentity)
                    ? persisted.State.RemoteVaultIdentity
                    : Guid.NewGuid().ToString("N"));

            var toUpload = config.SyncMediaVault
                ? localSnapshot.Blobs.Where(b => !remoteBlobs.TryGetValue(b.Name, out var prior) ||
                    !string.Equals(prior.Sha256, b.Sha256, StringComparison.OrdinalIgnoreCase)).ToList()
                : new List<CloudSyncBlobEntry>();

            long totalUpSize = Math.Max(1, toUpload.Sum(b => b.Length));
            long doneUpSize = 0;
            for (int i = 0; i < toUpload.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!_vault.IsCloudSyncSessionValid(localSnapshot.Epoch))
                    throw new OperationCanceledException("保险箱已锁定，同步已停止。");

                CloudSyncBlobEntry blob = toUpload[i];
                string filePath = localSnapshot.BlobPaths[blob.Name];
                progress?.Report(new CloudSyncProgress($"正在上传加密媒体 ({i + 1}/{toUpload.Count})…", 0.62 + 0.28 * doneUpSize / totalUpSize));
                await api.UploadMediaAsync(
                    blob, filePath,
                    bytes =>
                    {
                        doneUpSize += bytes;
                        progress?.Report(new CloudSyncProgress($"正在上传加密媒体 ({i + 1}/{toUpload.Count})…", 0.62 + 0.28 * Math.Min(1.0, (double)doneUpSize / totalUpSize)));
                    }, ct);
                uploadedBlobs++;
                uploadedBytes += blob.Length;
            }

            progress?.Report(new CloudSyncProgress("正在加密并提交云端目录清单…", 0.93));
            var uploadCatalog = finalCatalog;
            if (!config.SyncMediaVault || !config.SyncBookmarks)
            {
                var local = finalCatalog.OpenWithKey(0, masterKey);
                bool keepMedia = !config.SyncMediaVault && remoteManifest?.IncludesMedia == true;
                bool keepBookmarks = !config.SyncBookmarks && remoteManifest?.IncludesBookmarks == true;
                if ((keepMedia || keepBookmarks) && remoteOpened == null)
                {
                    var prior = await api.GetCatalogAsync(ct) ?? throw new InvalidDataException("云端目录缺失。");
                    if (prior.LongLength != remoteManifest!.CatalogLength ||
                        !Convert.ToHexString(SHA256.HashData(prior)).Equals(remoteManifest.CatalogSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("云端目录发生变化，请重试。");
                    var previous = CloudSyncCrypto.OpenCatalog(prior, syncKey);
                    remoteOpened = previous.OpenWithKey(0, masterKey);
                }
                if (!config.SyncBookmarks)
                {
                    // One bookmark tree owns both folders and website groups. Never
                    // replace a disabled tree with this device's private changes.
                    local.Bookmarks = keepBookmarks ? remoteOpened!.Bookmarks : [];
                    local.BookmarkFolders = keepBookmarks ? remoteOpened!.BookmarkFolders : [];
                    local.BookmarksMigrated = true;
                }
                else if (keepMedia)
                {
                    _ = VaultService.ValidateCloudMediaManifest(remoteOpened!, remoteManifest!.Blobs);
                    // Preserve previously uploaded media and the credentials protecting their slots.
                    remoteOpened!.Bookmarks = local.Bookmarks;
                    remoteOpened.BookmarkFolders = local.BookmarkFolders;
                    remoteOpened.BookmarksMigrated = local.BookmarksMigrated;
                    if (local.RealUsesKeyCredential)
                    {
                        remoteOpened.RealUsesKeyCredential = true;
                        remoteOpened.RealHashHex = local.RealHashHex;
                    }
                    local = remoteOpened;
                }
                else
                {
                    local.Items = [];
                    local.DecoyItems = [];
                    local.MediaDirectory = Models.MediaDirectory.Empty;
                    local.DecoyMediaDirectory = Models.MediaDirectory.Empty;
                    local.DecoyHashHex = local.DecoySaltHex = "";
                    local.NeedsMediaUpgrade = local.PeerNeedsMediaUpgrade = false;
                }
                uploadCatalog = VaultCatalog.Pack(local, finalCatalog.LocalWebsiteIdentity);
            }
            var outgoing = uploadCatalog.OpenWithKey(0,masterKey);
            SyncBaseline.Validate(outgoing,config.SyncMediaVault);
            var newBaseline = SyncBaseline.Capture(outgoing,config.SyncMediaVault,persisted.Baseline,config.SyncBookmarks);
            byte[] sealedCatalog = CloudSyncCrypto.SealCatalog(uploadCatalog, syncKey);
            string sealedCatalogSha = Convert.ToHexString(SHA256.HashData(sealedCatalog));
            await api.PutCatalogAsync(sealedCatalog, ct);

            var finalBlobs = config.SyncMediaVault
                ? localSnapshot.Blobs
                : (remoteManifest?.Blobs ?? new List<CloudSyncBlobEntry>());
            var newManifest = new CloudSyncManifest(
                SchemaVersion: 1,
                Revision: newRevision,
                VaultIdentity: vaultIdentity,
                UpdatedUtc: DateTime.UtcNow,
                DeviceId: config.DeviceId,
                DeviceName: config.DeviceName,
                CatalogSha256: sealedCatalogSha,
                CatalogLength: sealedCatalog.LongLength,
                IncludesMedia: config.SyncMediaVault || (remoteManifest?.IncludesMedia ?? false),
                Blobs: finalBlobs)
            {
                IncludesBookmarks = config.SyncBookmarks || (remoteManifest?.IncludesBookmarks ?? false)
            };

            byte[] sealedManifest = CloudSyncCrypto.SealManifest(newManifest, syncKey);
            await api.PutManifestAsync(sealedManifest, newRevision, finalBlobs, ct);

            if (rotation != null)
            {
                config.VaultSalt = rotation.KdfSaltHex;
                config.VaultIterations = rotation.KdfIterations;
                config.PasswordPending = false;
            }
            if (config.Protocol == 1 && mode == CloudSyncMode.ForceUpload && config.SyncMediaVault && remoteManifest != null)
            {
                var kept = finalBlobs.Select(b => b.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (CloudSyncBlobEntry oldBlob in remoteManifest.Blobs)
                {
                    if (kept.Contains(oldBlob.Name)) continue;
                    try
                    {
                        await api.DeleteBlobAsync(oldBlob.Name, ct);
                        deletedRemoteBlobs++;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn($"清理云端旧媒体块失败（{ex.GetType().Name}）");
                    }
                }
            }

            string finalSummary = direction switch
            {
                "merged" => $"已完成双向合并同步（版本 #{newRevision}，上传 {uploadedBlobs} 个 / 下载 {downloadedBlobs} 个媒体，共 {totalBookmarks} 条收藏 / {totalMediaItems} 个媒体）。",
                "force-upload" => $"已强制上传覆盖云端（版本 #{newRevision}，上传 {uploadedBlobs} 个媒体，清理 {deletedRemoteBlobs} 个旧块）。",
                _ => $"已上传至云端（版本 #{newRevision}，新增上传 {uploadedBlobs} 个加密媒体，共 {totalBookmarks} 条收藏 / {totalMediaItems} 个媒体）。"
            };
            var finalResult = new CloudSyncResult(direction, newRevision, uploadedBlobs, downloadedBlobs, deletedRemoteBlobs, uploadedBytes, downloadedBytes, totalBookmarks, totalMediaItems, finalSummary);
            persisted.State.RemoteMedia = newManifest.IncludesMedia && newManifest.Blobs.Count > 0;
            persisted.State.RemoteBookmarks = newManifest.IncludesBookmarks && HasBookmarks(outgoing);
            persisted.Baseline = newBaseline;
            SaveSyncSuccess(persisted, finalResult, ComputeCatalogFingerprint(finalCatalog), vaultIdentity);
            progress?.Report(new CloudSyncProgress("同步完成", 1.0));
            return finalResult;
        }
        catch (UnauthorizedAccessException ex)
        {
            const string revokedMsg = "当前设备登录已失效或已在其他设备下线，请重新登录云端同步。";
            if (_vault.IsCloudSyncSessionValid(epoch)) SaveSyncFailure(persisted, revokedMsg, sessionRevoked: true);
            throw new UnauthorizedAccessException(revokedMsg, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ex is SyncConflictException) persisted.State.Conflict = true;
            string detail = ex switch
            {
                SyncConflictException => ex.Message,
                System.Net.Http.HttpRequestException { StatusCode: { } status } => $"云服务返回 HTTP {(int)status}，请检查服务后重试。",
                System.Net.Http.HttpRequestException => "无法连接云服务，请检查网络后重试。",
                CryptographicException or InvalidDataException => "同步数据未通过完整性校验。",
                IOException => "同步期间读写文件失败，请检查磁盘和文件占用。",
                _ => $"同步未完成（0x{ex.HResult:X8}）。"
            };
            if (_vault.IsCloudSyncSessionValid(epoch)) SaveSyncFailure(persisted, detail, sessionRevoked: false);
            throw;
        }
        finally
        {
            if (masterKey != null) CryptographicOperations.ZeroMemory(masterKey);
            if (syncKey != null) CryptographicOperations.ZeroMemory(syncKey);
            if (!string.IsNullOrEmpty(downloadStage) && Directory.Exists(downloadStage))
            {
                try { Directory.Delete(downloadStage, recursive: true); } catch { }
            }
            _vault.Locked -= active.Cancel;
        }
    }

    public async Task RotateCloudPasswordAsync(byte[] previousMasterKey, CancellationToken ct = default)
    {
        long epoch = RequireMainSession();
        CancelAutoSync();
        // Record the pending change even when the caller cancels after changing the local key.
        await _syncLock.WaitAsync();
        try
        {
            EnsureOwner(epoch);
            await RotateUnderLockAsync(epoch,previousMasterKey,ct);
        }
        finally { _syncLock.Release(); StateChanged?.Invoke(); }
    }

    private async Task RotateUnderLockAsync(long epoch, byte[] previousMasterKey, CancellationToken ct)
    {
        var persisted = _store.Load(_vault.GetWebsiteAccountIdentity());
        if (!persisted.Config.IsSignedIn || !persisted.Config.SyncEnabled) return;

        var (newMasterKey, newSaltHex, newIterations, localIdentity) = _vault.CopyUnlockedCloudKeyMaterial();
        try
        {
            if (localIdentity != persisted.LocalVaultIdentity) throw new OperationCanceledException("本机保险箱已改变。");
            string oldAuth = CloudSyncCrypto.DeriveAuthHashHex(previousMasterKey, persisted.Config.Email);
            string newAuth = CloudSyncCrypto.DeriveAuthHashHex(newMasterKey, persisted.Config.Email);
            if (persisted.Config.Protocol == 2)
            {
                CancelAutoSync();
                persisted.Config.PasswordPending = true;
                _store.Save(persisted);
                StateChanged?.Invoke();
                if (persisted.State.Conflict || !persisted.Config.SyncMediaVault && persisted.State.RemoteMedia ||
                    !persisted.Config.SyncBookmarks && persisted.State.RemoteBookmarks)
                    throw new InvalidOperationException("请先解决同步冲突或恢复完整的同步范围。");
                ct.ThrowIfCancellationRequested();
                using var grant = new StealthCloudApiClient(persisted.Config);
                await grant.AuthorizeVaultAsync(persisted.Config,oldAuth,persisted.Config.VaultSalt,persisted.Config.VaultIterations,false,ct);
                await SyncUnderLockAsync(epoch,CloudSyncMode.ForceUpload,null,ct,new(oldAuth,newSaltHex,newIterations,newAuth));
                return;
            }
            using var api = new StealthCloudApiClient(persisted.Config);
            await api.RotatePasswordAsync(oldAuth, newSaltHex, newIterations, newAuth, ct);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(newMasterKey);
        }

        // Re-upload re-encrypted catalog & re-encrypted media blobs with the new SyncKey
        await SyncUnderLockAsync(epoch,CloudSyncMode.ForceUpload, null, ct, null);
    }

    public async Task LogoutAsync(CancellationToken ct = default) => _ = await DisconnectAsync(ct);

    internal async Task<bool> DisconnectAsync(CancellationToken ct)
    {
        long epoch = RequireMainSession();
        CancelAutoSync();
        await _syncLock.WaitAsync(ct);
        try
        {
            EnsureOwner(epoch);
            var profile = _store.Load(_vault.GetWebsiteAccountIdentity());
            // Remove the on-disk session first, even if a remote request fails or times out.
            _store.Clear(profile.LocalVaultIdentity);
            if (!profile.Config.IsSignedIn) return true;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                using var api = new StealthCloudApiClient(profile.Config);
                await api.LogoutAsync(deadline.Token);
                return true;
            }
            catch { return false; }
        }
        finally { _syncLock.Release(); StateChanged?.Invoke(); }
    }

    internal async Task DetachTransferredSessionAsync(CloudSyncConfig transferred)
    {
        CancelAutoSync();
        await _syncLock.WaitAsync();
        try
        {
            var profile = _store.Load(_vault.GetWebsiteAccountIdentity());
            if (profile.Config.SessionId == transferred.SessionId && profile.Config.UserId == transferred.UserId &&
                profile.Config.EffectiveServerUrl == transferred.EffectiveServerUrl && !profile.Config.SyncEnabled)
                _store.Clear(profile.LocalVaultIdentity);
        }
        finally { _syncLock.Release(); StateChanged?.Invoke(); }
    }

    internal async Task RetryRotationAsync(string oldPassword, CancellationToken ct)
    {
        long epoch = RequireMainSession();
        var config = CurrentAccount();
        if (!config.PasswordPending || config.Protocol != 2 || config.VaultSalt.Length != 32 ||
            config.VaultIterations is < 100000 or > 2000000) throw new InvalidOperationException("请重新登录账号。");
        byte[] previous = await Task.Run(()=>CryptoService.DeriveKey(oldPassword,Convert.FromHexString(config.VaultSalt),config.VaultIterations),ct);
        try
        {
            EnsureOwner(epoch);
            if (CurrentAccount().SessionId != config.SessionId) throw new OperationCanceledException();
            await RotateCloudPasswordAsync(previous,ct);
        }
        finally { CryptographicOperations.ZeroMemory(previous); }
    }

    private void SaveSyncSuccess(CloudSyncPersistedProfile persisted, CloudSyncResult result, string? catalogSha, string? vaultIdentity)
    {
        DateTime nowUtc = DateTime.UtcNow;
        persisted.State.LastSyncedRevision = result.Revision;
        persisted.Config.RemoteRevision = result.Revision;
        persisted.State.ScopeChanged = false;
        persisted.State.Conflict = false;
        if (!string.IsNullOrEmpty(catalogSha))
            persisted.State.LastSyncedCatalogSha256 = catalogSha;
        if (!string.IsNullOrEmpty(vaultIdentity))
            persisted.State.RemoteVaultIdentity = vaultIdentity;
        persisted.State.LastSyncedUtc = nowUtc;
        persisted.State.LastSummary = result.Summary;
        persisted.State.LastError = string.Empty;
        persisted.State.SessionRevoked = false;
        persisted.State.LastKnownBookmarkCount = result.TotalBookmarks;
        persisted.State.LastKnownMediaCount = result.TotalMediaItems;
        persisted.State.AddHistory(new CloudSyncHistoryEntry
        {
            TimestampUtc = nowUtc,
            Direction = result.Direction,
            Succeeded = true,
            Revision = result.Revision,
            UploadedBlobs = result.UploadedBlobs,
            DownloadedBlobs = result.DownloadedBlobs,
            DeletedRemoteBlobs = result.DeletedRemoteBlobs,
            UploadedBytes = result.UploadedBytes,
            DownloadedBytes = result.DownloadedBytes,
            TotalBookmarks = result.TotalBookmarks,
            TotalMediaItems = result.TotalMediaItems,
            Summary = result.Summary
        });
        _store.Save(persisted);
        StateChanged?.Invoke();
    }

    private void SaveSyncFailure(CloudSyncPersistedProfile persisted, string message, bool sessionRevoked)
    {
        DateTime nowUtc = DateTime.UtcNow;
        persisted.State.LastError = message;
        if (sessionRevoked)
        {
            persisted.State.SessionRevoked = true;
            persisted.State.LastSummary = message;
        }
        persisted.State.AddHistory(new CloudSyncHistoryEntry
        {
            TimestampUtc = nowUtc,
            Direction = "error",
            Succeeded = false,
            Revision = persisted.State.LastSyncedRevision,
            TotalBookmarks = persisted.State.LastKnownBookmarkCount,
            TotalMediaItems = persisted.State.LastKnownMediaCount,
            Summary = message
        });
        _store.Save(persisted);
        StateChanged?.Invoke();
    }

    private async Task RecordExpiredSessionAsync(long epoch, CloudSyncPersistedProfile original)
    {
        await _syncLock.WaitAsync();
        try
        {
            if (_vault.CloudProfileIdentityForSession(epoch) == original.LocalVaultIdentity)
                MarkSessionRevoked(original);
        }
        finally { _syncLock.Release(); StateChanged?.Invoke(); }
    }

    private void MarkSessionRevoked(CloudSyncPersistedProfile original)
    {
        var current = _store.Load(original.LocalVaultIdentity);
        if (current.Config.SessionId != original.Config.SessionId) return;
        if (!current.Config.IsSignedIn) return;
        current.State.SessionRevoked = true;
        current.State.LastSummary = "当前设备登录已失效或已在其他设备下线，请重新登录云端同步。";
        current.State.LastError = current.State.LastSummary;
        _store.Save(current);
        StateChanged?.Invoke();
    }

    internal static string ValidateEmail(string email)
    {
        string normalized = CloudSyncCrypto.NormalizeEmail(email);
        if (normalized.Length is < 5 or > 254 || normalized.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            !System.Net.Mail.MailAddress.TryCreate(normalized,out var address) || address.Address != normalized ||
            !address.Host.Contains('.') || address.Host.EndsWith('.'))
            throw new ArgumentException("请输入有效的邮箱地址。");
        return normalized;
    }

    private static string ComputeCatalogFingerprint(VaultCatalog catalog)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (CatalogSlot slot in catalog.Slots)
            hash.AppendData(slot.Body);
        foreach (string proof in catalog.Inventory)
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(proof));
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
