using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace StealthWorkspace.Services;

public enum AppUpdateState
{
    Idle = 0,
    Checking = 1,
    UpToDate = 2,
    UpdateAvailable = 3,
    Downloading = 4,
    ReadyToRestart = 5,
    Error = 6
}

public sealed record AppUpdateInfo(
    string Version,
    string? NumericVersion,
    DateTimeOffset? PublishedAtUtc,
    IReadOnlyList<string> Notes,
    string ReleaseUrl,
    string RuntimeIdentifier,
    string? PackageUrl,
    string? PackageSha256,
    long? PackageSizeBytes,
    string? InstallerUrl,
    string? InstallerSha256,
    string SourceName,
    string? DirectPackageUrl = null)
{
    public bool CanAutoApply =>
        !string.IsNullOrWhiteSpace(PackageUrl) &&
        AppUpdateService.IsValidSha256Hex(PackageSha256);
}

public enum OneClickUpdateStatus
{
    UpToDate = 0,
    ReadyToApply = 1,
    ManualDownloadRequired = 2
}

public sealed record OneClickUpdateResult(
    OneClickUpdateStatus Status,
    string CurrentVersion,
    AppUpdateInfo? Latest,
    StagedAppUpdate? Staged,
    string Message);

public sealed record AppUpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    AppUpdateInfo? Latest,
    string Summary);

public sealed record AppUpdateProgress(
    string Stage,
    long BytesReceived,
    long? TotalBytes,
    double Fraction);

public sealed record StagedAppUpdate(
    AppUpdateInfo Info,
    string StageRoot,
    string AppDirectory,
    string PackageZipPath);

public static class AppUpdateVersion
{
    private static readonly Regex RcRegex = new(@"^RC(\d+)\.(\d+)\.(\d+)(?:\s*\(.*\))?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SemverRegex = new(@"^v?(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?(?:[-+].*)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal readonly record struct ParsedVersion(bool IsRelease, int Major, int Minor, int Patch, int Revision);

    internal static bool TryParse(string? raw, out ParsedVersion parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();

        var rc = RcRegex.Match(s);
        if (rc.Success &&
            int.TryParse(rc.Groups[1].Value, out int rMaj) &&
            int.TryParse(rc.Groups[2].Value, out int rMin) &&
            int.TryParse(rc.Groups[3].Value, out int rPat))
        {
            parsed = new ParsedVersion(IsRelease: false, rMaj, rMin, rPat, 0);
            return true;
        }

        var sem = SemverRegex.Match(s);
        if (sem.Success &&
            int.TryParse(sem.Groups[1].Value, out int sMaj) &&
            int.TryParse(sem.Groups[2].Value, out int sMin) &&
            int.TryParse(sem.Groups[3].Value, out int sPat))
        {
            int sRev = sem.Groups[4].Success && int.TryParse(sem.Groups[4].Value, out int rev) ? rev : 0;
            // Numeric 0.x.y.z maps to RCx.y.z in Stealth's versioning scheme.
            if (sMaj == 0 && sem.Groups[4].Success)
            {
                parsed = new ParsedVersion(IsRelease: false, sMin, sPat, sRev, 0);
                return true;
            }
            parsed = new ParsedVersion(IsRelease: true, sMaj, sMin, sPat, sRev);
            return true;
        }

        return false;
    }

    public static int Compare(string? left, string? right)
    {
        bool okL = TryParse(left, out var l);
        bool okR = TryParse(right, out var r);
        if (!okL && !okR) return string.Compare(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
        if (!okL) return -1;
        if (!okR) return 1;

        int cmp = l.IsRelease.CompareTo(r.IsRelease);
        if (cmp != 0) return cmp;
        cmp = l.Major.CompareTo(r.Major);
        if (cmp != 0) return cmp;
        cmp = l.Minor.CompareTo(r.Minor);
        if (cmp != 0) return cmp;
        cmp = l.Patch.CompareTo(r.Patch);
        if (cmp != 0) return cmp;
        return l.Revision.CompareTo(r.Revision);
    }

    public static bool IsNewer(string? candidate, string? current) => Compare(candidate, current) > 0;
}

public sealed class AppUpdateService
{
    // Update requests never inherit account endpoints, tokens or user-configured sync hosts.
    private const string UpdateOrigin = "https://updates.stealthworkspace.win";
    public const string DefaultFeedUrl = UpdateOrigin + "/v1/updates/latest.json";
    private const string ReleaseApi = "https://api.github.com/repos/canonliuliang/StealthWorkspace/releases";
    public const string GitHubLatestReleaseUrl = ReleaseApi + "/latest";
    internal const string PreviewReleasesUrl = ReleaseApi + "?per_page=10";

    private const long MaxPackageBytes = 600L * 1024 * 1024; // 600 MiB safety ceiling
    private const long MaxExtractedBytes = 1536L * 1024 * 1024; // 1.5 GiB safety ceiling
    private const int MaxZipEntries = 4096;

    private static readonly Lazy<AppUpdateService> Shared = new(() => new AppUpdateService());
    public static AppUpdateService Instance => Shared.Value;

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private readonly HttpClient _http;
    private readonly string _primaryFeedUrl;
    private readonly string? _fallbackGitHubUrl;
    private readonly string _currentVersion;
    private readonly string _runtimeIdentifier;
    private readonly string _updatesRoot;
    private readonly bool _allowLoopbackHttp;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private bool _startupCheckTriggered;

    public event Action? StateChanged;

    public AppUpdateState State { get; private set; } = AppUpdateState.Idle;
    public AppUpdateInfo? AvailableUpdate { get; private set; }
    public StagedAppUpdate? StagedUpdate { get; private set; }
    public AppUpdateProgress? LastProgress { get; private set; }
    public string StatusMessage { get; private set; } = string.Empty;
    public DateTimeOffset? LastCheckedUtc { get; private set; }

    public bool IsBusy => State is AppUpdateState.Checking or AppUpdateState.Downloading;

    private AppUpdateService()
        : this(
            SharedHttp,
            DefaultFeedUrl,
            GitHubLatestReleaseUrl,
            AppInfo.ProductVersion,
            ResolveCurrentRuntimeIdentifier(),
            GetDefaultUpdatesRoot(),
            allowLoopbackHttp: false)
    {
    }

    internal AppUpdateService(
        HttpClient http,
        string primaryFeedUrl,
        string? fallbackGitHubUrl,
        string currentVersion,
        string runtimeIdentifier,
        string updatesRoot,
        bool allowLoopbackHttp)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _primaryFeedUrl = primaryFeedUrl;
        _fallbackGitHubUrl = fallbackGitHubUrl;
        _currentVersion = currentVersion;
        _runtimeIdentifier = runtimeIdentifier;
        _updatesRoot = Path.GetFullPath(updatesRoot);
        _allowLoopbackHttp = allowLoopbackHttp;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5
        };
        var client = new HttpClient(handler)
        {
            MaxResponseContentBufferSize = 1024 * 1024,
            Timeout = TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("StealthWorkspace", SafeHeaderVersion()));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    private static string SafeHeaderVersion()
    {
        try
        {
            string v = Regex.Replace(AppInfo.ProductVersion, @"[^A-Za-z0-9._-]", "");
            return string.IsNullOrEmpty(v) ? "1.0" : v;
        }
        catch
        {
            return "1.0";
        }
    }

    public static string ResolveCurrentRuntimeIdentifier()
    {
        try
        {
            string rid = AppInfo.RuntimeIdentifier;
            if (rid is "win-x64" or "win-arm64") return rid;
        }
        catch { }

        return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
    }

    public static string GetDefaultUpdatesRoot()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "StealthWorkspace", "Updates");
    }

    public static bool IsValidSha256Hex(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string s = value.Trim();
        if (s.Length != 64) return false;
        foreach (char c in s)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return true;
    }

    public static Uri ValidateUpdateUrl(string url, bool allowLoopbackHttp = false)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            throw new InvalidDataException("更新地址格式无效。");
        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidDataException("更新地址不允许包含账号凭据。");
        if (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && uri.IsDefaultPort &&
            (uri.GetLeftPart(UriPartial.Authority) == UpdateOrigin && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
             uri.AbsolutePath is "/v1/updates/latest.json" or "/v1/updates/download/win-x64" or "/v1/updates/download/win-arm64"
                 or "/v1/updates/installer/win-x64" or "/v1/updates/installer/win-arm64" ||
             uri.Host == "github.com" && (uri.AbsolutePath == "/canonliuliang/StealthWorkspace/releases" ||
             uri.AbsolutePath.StartsWith("/canonliuliang/StealthWorkspace/releases/", StringComparison.Ordinal)) ||
             uri.AbsoluteUri is GitHubLatestReleaseUrl or PreviewReleasesUrl ||
             uri.Host == "api.github.com" && uri.AbsolutePath.StartsWith("/repos/canonliuliang/StealthWorkspace/releases/tags/", StringComparison.Ordinal)))
            return uri;
        if (allowLoopbackHttp && uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback)
            return uri;
        throw new InvalidDataException("为确保安全，更新源和安装包必须使用 HTTPS 加密连接。");
    }

    public void TriggerStartupCheckOnce()
    {
        if (_startupCheckTriggered || SmokeTest.Enabled || VaultService.Instance.IsDecoyMode) return;
        if (!SettingsService.Instance.Data.AutoCheckUpdates) return;
        _startupCheckTriggered = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(3500);
                if (SmokeTest.Enabled || VaultService.Instance.IsDecoyMode) return;
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await CheckForUpdatesAsync(silent: true, cts.Token);
            }
            catch
            {
                // Silent background check never disturbs the user on offline machines.
            }
        });
    }

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(bool silent = false, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (StagedUpdate != null && AppUpdateVersion.IsNewer(StagedUpdate.Info.Version, _currentVersion))
            {
                State = AppUpdateState.ReadyToRestart;
                StatusMessage = $"新版本 {StagedUpdate.Info.Version} 已就绪，重启后立即生效。";
                NotifyStateChanged();
                return new AppUpdateCheckResult(true, _currentVersion, StagedUpdate.Info, StatusMessage);
            }

            State = AppUpdateState.Checking;
            if (!silent) StatusMessage = "正在检查更新…";
            NotifyStateChanged();

            AppUpdateInfo? latest = null;
            Exception? primaryError = null;

            using var checkTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            checkTimeout.CancelAfter(TimeSpan.FromSeconds(20));

            try
            {
                using var primaryTimeout = CancellationTokenSource.CreateLinkedTokenSource(checkTimeout.Token);
                primaryTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                latest = await FetchCustomFeedAsync(_primaryFeedUrl, primaryTimeout.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                primaryError = ex;
                AppLog.Warn($"主更新源暂不可用 ({ex.GetType().Name})，尝试备用更新源。");
            }

            if (latest == null && !string.IsNullOrWhiteSpace(_fallbackGitHubUrl))
            {
                try
                {
                    // GitHub's /latest omits prereleases. Keep tag verification and stable clients independent.
                    string fallback = _fallbackGitHubUrl == GitHubLatestReleaseUrl &&
                        _currentVersion.StartsWith("RC", StringComparison.OrdinalIgnoreCase)
                        ? PreviewReleasesUrl : _fallbackGitHubUrl;
                    latest = await FetchGitHubReleaseAsync(fallback, checkTimeout.Token);
                    if (latest == null) throw new InvalidDataException("备用更新源没有可核实的版本。");
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    if (primaryError != null)
                        AppLog.Warn($"备用更新源检查失败: {ex.GetType().Name}");
                    throw new InvalidOperationException("暂时无法核实最新发行版本，请稍后重新检查。", ex);
                }
            }

            LastCheckedUtc = DateTimeOffset.UtcNow;

            if (latest == null)
            {
                State = AppUpdateState.UpToDate;
                AvailableUpdate = null;
                StatusMessage = $"当前已是最新版本（{_currentVersion}）。";
                NotifyStateChanged();
                return new AppUpdateCheckResult(false, _currentVersion, null, StatusMessage);
            }

            bool isNewer = AppUpdateVersion.IsNewer(latest.Version, _currentVersion);
            if (isNewer)
            {
                AvailableUpdate = latest;
                State = AppUpdateState.UpdateAvailable;
                StatusMessage = latest.CanAutoApply
                    ? $"发现新版本 {latest.Version}（当前 {_currentVersion}），支持应用内一键更新。"
                    : $"发现新版本 {latest.Version}（当前 {_currentVersion}），可前往发布页下载安装包。";
            }
            else
            {
                AvailableUpdate = latest;
                State = AppUpdateState.UpToDate;
                StatusMessage = $"当前已是最新版本（{_currentVersion}）。";
            }

            NotifyStateChanged();
            return new AppUpdateCheckResult(isNewer, _currentVersion, latest, StatusMessage);
        }
        catch (OperationCanceledException)
        {
            State = AvailableUpdate != null && AppUpdateVersion.IsNewer(AvailableUpdate.Version, _currentVersion)
                ? AppUpdateState.UpdateAvailable
                : AppUpdateState.Idle;
            StatusMessage = "已取消检查更新。";
            NotifyStateChanged();
            throw;
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                State = AppUpdateState.Error;
                StatusMessage = ex.Message;
                NotifyStateChanged();
                throw;
            }
            State = AppUpdateState.Idle;
            NotifyStateChanged();
            return new AppUpdateCheckResult(false, _currentVersion, null, string.Empty);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<OneClickUpdateResult> OneClickUpdateAsync(
        IProgress<AppUpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (StagedUpdate != null && AppUpdateVersion.IsNewer(StagedUpdate.Info.Version, _currentVersion))
        {
            return new OneClickUpdateResult(
                OneClickUpdateStatus.ReadyToApply,
                _currentVersion,
                StagedUpdate.Info,
                StagedUpdate,
                $"新版本 {StagedUpdate.Info.Version} 已就绪，正在重启完成更新…");
        }

        var check = await CheckForUpdatesAsync(silent: false, ct);
        if (!check.UpdateAvailable || check.Latest == null)
        {
            return new OneClickUpdateResult(
                OneClickUpdateStatus.UpToDate,
                _currentVersion,
                check.Latest,
                null,
                check.Summary);
        }

        if (!check.Latest.CanAutoApply)
        {
            return new OneClickUpdateResult(
                OneClickUpdateStatus.ManualDownloadRequired,
                _currentVersion,
                check.Latest,
                null,
                check.Summary);
        }

        var staged = await DownloadAndStageUpdateAsync(check.Latest, progress, ct);
        return new OneClickUpdateResult(
            OneClickUpdateStatus.ReadyToApply,
            _currentVersion,
            check.Latest,
            staged,
            $"新版本 {check.Latest.Version} 已校验通过，正在重启并完成升级…");
    }

    public async Task<StagedAppUpdate> DownloadAndStageUpdateAsync(
        AppUpdateInfo info,
        IProgress<AppUpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (!info.CanAutoApply || string.IsNullOrWhiteSpace(info.PackageUrl) || string.IsNullOrWhiteSpace(info.PackageSha256))
            throw new InvalidOperationException("该版本缺少完整的 SHA-256 校验信息，请前往发布页手动下载安装包。");

        Uri primaryUri = ValidateUpdateUrl(info.PackageUrl, _allowLoopbackHttp);
        Uri? fallbackUri = !string.IsNullOrWhiteSpace(info.DirectPackageUrl) &&
                           !string.Equals(info.DirectPackageUrl.Trim(), info.PackageUrl.Trim(), StringComparison.OrdinalIgnoreCase)
            ? ValidateUpdateUrl(info.DirectPackageUrl, _allowLoopbackHttp)
            : null;
        string expectedSha = info.PackageSha256.Trim().ToLowerInvariant();

        await _gate.WaitAsync(ct);
        string stageRoot = Path.Combine(_updatesRoot, "stage-" + Guid.NewGuid().ToString("N")[..12]);
        string zipPath = Path.Combine(stageRoot, "package.zip");
        string extractDir = Path.Combine(stageRoot, "app");

        try
        {
            State = AppUpdateState.Downloading;
            StagedUpdate = null;
            StatusMessage = $"正在下载 {info.Version} 更新包…";
            ReportProgress(progress, $"发现新版本 {info.Version}，正在连接更新服务器…", 0, info.PackageSizeBytes, 0.02);

            SafeFileSystem.EnsureWorkspaceDirectory(_updatesRoot);
            CleanupStaleStages(_updatesRoot, keepStageRoot: null);
            Directory.CreateDirectory(stageRoot);

            try
            {
                await DownloadAndVerifyFileAsync(primaryUri, zipPath, info.PackageSizeBytes, expectedSha, progress, ct);
            }
            catch (Exception ex) when (fallbackUri != null && ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                AppLog.Warn($"主下载通道失败 ({ex.GetType().Name})，自动切换备用直连源重试。");
                try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                ReportProgress(progress, "主通道繁忙，正在切换备用下载通道…", 0, info.PackageSizeBytes, 0.03);
                await DownloadAndVerifyFileAsync(fallbackUri, zipPath, info.PackageSizeBytes, expectedSha, progress, ct);
            }

            if (string.IsNullOrEmpty(_fallbackGitHubUrl) || !Regex.IsMatch(info.Version, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z"))
                throw new InvalidDataException("无法确认此版本的官方发行记录。");
            var releaseApi = new Uri(new Uri(_fallbackGitHubUrl), "tags/" + info.Version);
            string? officialSha = await GetOfficialDigestAsync(releaseApi, info.Version, ct);
            if (!string.Equals(officialSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("下载摘要与该版本的 GitHub 官方发行资产不一致，更新未安装。");

            ReportProgress(progress, "官方发行摘要已核对，正在解压更新包…", 0, null, 0.86);
            SafeExtractAndValidateZip(zipPath, extractDir, info.Version, _runtimeIdentifier);
            try { File.Delete(zipPath); } catch { }

            var staged = new StagedAppUpdate(info, stageRoot, extractDir, zipPath);
            StagedUpdate = staged;
            AvailableUpdate = info;
            State = AppUpdateState.ReadyToRestart;
            StatusMessage = $"新版本 {info.Version} 已下载并校验完成，正在准备重启更新…";
            ReportProgress(progress, StatusMessage, 1, 1, 1.0);
            NotifyStateChanged();
            return staged;
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(stageRoot);
            if (ex is OperationCanceledException)
            {
                State = AppUpdateState.UpdateAvailable;
                StatusMessage = "已取消更新下载。";
            }
            else
            {
                State = AppUpdateState.Error;
                StatusMessage = "更新下载失败：" + ex.Message;
            }
            NotifyStateChanged();
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DownloadAndVerifyFileAsync(
        Uri packageUri,
        string zipPath,
        long? declaredSize,
        string expectedSha,
        IProgress<AppUpdateProgress>? progress,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, packageUri);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"下载更新包失败（HTTP {(int)resp.StatusCode}）。");

        long? totalBytes = resp.Content.Headers.ContentLength ?? declaredSize;
        if (totalBytes.HasValue && totalBytes.Value > MaxPackageBytes)
            throw new InvalidDataException("更新包大小超出安全限制。");

        await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
        await using var fileStream = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        byte[] buffer = new byte[81920];
        long received = 0;
        long lastReportTick = 0;

        while (true)
        {
            int read = await netStream.ReadAsync(buffer, ct);
            if (read == 0) break;
            received += read;
            if (received > MaxPackageBytes)
                throw new InvalidDataException("更新包大小超出安全限制。");

            hasher.AppendData(buffer, 0, read);
            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);

            long nowTick = Environment.TickCount64;
            if (nowTick - lastReportTick >= 120 || (totalBytes.HasValue && received == totalBytes.Value))
            {
                lastReportTick = nowTick;
                double frac = totalBytes is > 0 ? Math.Clamp(received / (double)totalBytes.Value * 0.80, 0.02, 0.80) : 0.40;
                ReportProgress(progress, FormatDownloadText(received, totalBytes), received, totalBytes, frac);
            }
        }

        await fileStream.FlushAsync(ct);
        string actualSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actualSha), Encoding.ASCII.GetBytes(expectedSha)))
            throw new InvalidDataException("更新包 SHA-256 完整性校验失败，已自动丢弃该下载文件。");
    }

    public bool LaunchApplyUpdateAndRequestExit()
    {
        var staged = StagedUpdate;
        if (staged == null) return false;
        if (AppSelfUpdater.RunningElevated())
            throw new InvalidOperationException("请以普通用户权限重新启动 Stealth 后安装更新。");
        string targetDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string helperExe = Path.Combine(staged.AppDirectory, "StealthWorkspace.exe");
        if (!File.Exists(helperExe))
            throw new FileNotFoundException("暂存的新版本程序缺失，请重新下载更新。", helperExe);

        // Lock the vault before handing off to the updater helper.
        try { VaultService.Instance.Lock(); } catch { }

        var psi = new ProcessStartInfo
        {
            FileName = helperExe,
            WorkingDirectory = staged.AppDirectory,
            UseShellExecute = false
        };
        psi.ArgumentList.Add(AppSelfUpdater.ApplyUpdateArg);
        psi.ArgumentList.Add("--pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        psi.ArgumentList.Add("--source");
        psi.ArgumentList.Add(staged.AppDirectory);
        psi.ArgumentList.Add("--target");
        psi.ArgumentList.Add(targetDir);
        psi.ArgumentList.Add("--stage-root");
        psi.ArgumentList.Add(staged.StageRoot);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动内置更新程序。");
        AppLog.Info($"已启动内置自更新进程 (PID={proc.Id})，目标版本 {staged.Info.Version}。");
        return true;
    }

    internal static void SafeExtractAndValidateZip(string zipPath, string extractDir, string expectedVersion, string expectedRuntime)
    {
        Directory.CreateDirectory(extractDir);
        string fullRoot = Path.GetFullPath(extractDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count == 0)
            throw new InvalidDataException("更新压缩包为空。");
        if (archive.Entries.Count > MaxZipEntries)
            throw new InvalidDataException("更新压缩包文件数量超出安全上限。");

        long totalExtracted = 0;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName)) continue;

            // Reject Unix symlink entries (0xA000 in upper 16 bits of ExternalAttributes)
            int unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixMode == 0xA000)
                throw new InvalidDataException($"更新包包含不允许的符号链接：{entry.FullName}");

            string normalized = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(normalized) || normalized.Contains("..", StringComparison.Ordinal))
                throw new InvalidDataException($"更新包包含非法路径：{entry.FullName}");

            string destination = WorkspaceFileName.FullPath(Path.Combine(extractDir, normalized));
            if (!destination.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"更新包路径越界：{entry.FullName}");

            string relative = destination[fullRoot.Length..];
            if (AppSelfUpdater.IsProtectedUserDataRelativePath(relative))
                throw new InvalidDataException($"更新包不应包含用户数据路径：{relative}");

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destination);
                continue;
            }

            string? parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            using var entryStream = entry.Open();
            using var outStream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            byte[] buf = new byte[65536];
            int n;
            while ((n = entryStream.Read(buf, 0, buf.Length)) > 0)
            {
                totalExtracted += n;
                if (totalExtracted > MaxExtractedBytes)
                    throw new InvalidDataException("更新包解压后体积超出安全上限。");
                outStream.Write(buf, 0, n);
            }
        }

        // Verify essential application files exist in extracted directory
        foreach (string required in new[]
        {
            "StealthWorkspace.exe",
            "StealthWorkspace.dll",
            "StealthWorkspace.deps.json",
            "StealthWorkspace.runtimeconfig.json",
            "StealthWorkspace.pri",
            Path.Combine("Assets", "AppIcon.ico")
        })
        {
            if (!File.Exists(Path.Combine(extractDir, required)))
                throw new InvalidDataException($"更新包不完整，缺少核心文件：{required}");
        }

        // All distributable packages carry the build identity produced by the packager.
        string manifestPath = Path.Combine(extractDir, "build-manifest.json");
        if (!File.Exists(manifestPath) || new FileInfo(manifestPath).Length > 1024 * 1024)
            throw new InvalidDataException("更新包的构建清单缺失或过大。");
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        if (!string.Equals(GetString(manifest.RootElement, "productVersion"), expectedVersion, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(GetString(manifest.RootElement, "runtimeIdentifier"), expectedRuntime, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新包的版本或架构与所选发行不符。");
    }

    private async Task<AppUpdateInfo?> FetchCustomFeedAsync(string feedUrl, CancellationToken ct)
    {
        Uri uri = ValidateUpdateUrl(feedUrl, _allowLoopbackHttp);
        using var resp = await _http.GetAsync(uri, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string? version = GetString(root, "version") ?? GetString(root, "productVersion");
        if (string.IsNullOrWhiteSpace(version)) return null;
        if (!AppUpdateVersion.TryParse(version, out _)) throw new InvalidDataException("更新清单版本无效。");

        string? numericVersion = GetString(root, "numericVersion");
        DateTimeOffset? published = TryGetDateTimeOffset(root, "publishedAtUtc");
        string releaseUrl = GetString(root, "releaseUrl") ?? AboutInfo.Repository + "/releases";
        if (!string.IsNullOrWhiteSpace(releaseUrl))
            ValidateUpdateUrl(releaseUrl, _allowLoopbackHttp);

        var notes = ParseNotes(root);

        string? pkgUrl = null;
        string? directPkgUrl = null;
        string? pkgSha = null;
        long? pkgSize = null;
        string? installerUrl = null;
        string? installerSha = null;

        if (root.TryGetProperty("packages", out var packages) &&
            packages.ValueKind == JsonValueKind.Object &&
            packages.TryGetProperty(_runtimeIdentifier, out var pkg) &&
            pkg.ValueKind == JsonValueKind.Object)
        {
            pkgUrl = GetString(pkg, "url");
            directPkgUrl = GetString(pkg, "directUrl") ?? GetString(pkg, "upstreamUrl");
            pkgSha = GetString(pkg, "sha256");
            if (pkg.TryGetProperty("sizeBytes", out var sz) && sz.TryGetInt64(out long bytes) && bytes > 0)
                pkgSize = bytes;
            installerUrl = GetString(pkg, "installerUrl");
            installerSha = GetString(pkg, "installerSha256");

            if (!string.IsNullOrWhiteSpace(pkgUrl)) ValidateUpdateUrl(pkgUrl, _allowLoopbackHttp);
            if (!string.IsNullOrWhiteSpace(directPkgUrl)) ValidateUpdateUrl(directPkgUrl, _allowLoopbackHttp);
            if (!string.IsNullOrWhiteSpace(installerUrl)) ValidateUpdateUrl(installerUrl, _allowLoopbackHttp);
        }

        return new AppUpdateInfo(
            Version: version.Trim(),
            NumericVersion: numericVersion,
            PublishedAtUtc: published,
            Notes: notes,
            ReleaseUrl: releaseUrl,
            RuntimeIdentifier: _runtimeIdentifier,
            PackageUrl: pkgUrl,
            PackageSha256: pkgSha,
            PackageSizeBytes: pkgSize,
            InstallerUrl: installerUrl,
            InstallerSha256: installerSha,
            SourceName: "Stealth Cloud",
            DirectPackageUrl: directPkgUrl);
    }

    private async Task<string?> GetOfficialDigestAsync(Uri releaseApi, string version, CancellationToken ct)
    {
        try
        {
            var release = await FetchGitHubReleaseAsync(releaseApi.AbsoluteUri, ct);
            return release?.Version == version ? release.PackageSha256 : null;
        }
        catch (HttpRequestException error) when (
            error.StatusCode == HttpStatusCode.TooManyRequests &&
            releaseApi.AbsoluteUri == $"{ReleaseApi}/tags/{version}")
        {
            // Keep the second check independent of the Worker even when the shared GitHub API quota runs out.
            // Never use this alternate source for a missing, conflicting or malformed digest.
            var sums = ValidateUpdateUrl($"{AboutInfo.Repository}/releases/download/{version}/SHA256SUMS.txt");
            using var response = await _http.GetAsync(sums, ct);
            response.EnsureSuccessStatusCode();
            return ExtractSha256FromSums(await response.Content.ReadAsStringAsync(ct), $"Stealth-{version}-{_runtimeIdentifier}.zip");
        }
    }

    private static JsonElement SelectPublicPreview(JsonElement releases)
    {
        if (releases.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("备用更新源返回的版本列表无效。");
        string? best = null;
        JsonElement selected = default;
        foreach (var item in releases.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                GetString(item, "tag_name") is not { } tag ||
                !Regex.IsMatch(tag, @"\ARC[0-9]+\.[0-9]+\.[0-9]+\z") || !AppUpdateVersion.TryParse(tag, out _) ||
                (best != null && !AppUpdateVersion.IsNewer(tag, best)) ||
                TryGetDateTimeOffset(item, "published_at") == null ||
                GetString(item, "html_url") != $"{AboutInfo.Repository}/releases/tag/{tag}" ||
                !item.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                continue;

            // Publication creates a release before the native builds finish. The checksum list arrives last.
            bool Uploaded(string name) => assets.EnumerateArray().Count(asset =>
                asset.ValueKind == JsonValueKind.Object && GetString(asset, "name") == name &&
                GetString(asset, "state") == "uploaded" &&
                GetString(asset, "browser_download_url") == $"{AboutInfo.Repository}/releases/download/{tag}/{name}") == 1;
            if (!Uploaded("SHA256SUMS.txt") || !Uploaded($"Stealth-{tag}-win-arm64.zip") ||
                !Uploaded($"Stealth-{tag}-win-x64.zip")) continue;
            selected = item;
            best = tag;
        }
        if (best == null) throw new InvalidDataException("备用更新源暂无完整的公开预览版。");
        return selected;
    }

    private async Task<AppUpdateInfo?> FetchGitHubReleaseAsync(string apiUrl, CancellationToken ct)
    {
        Uri uri = ValidateUpdateUrl(apiUrl, _allowLoopbackHttp);
        using var resp = await _http.GetAsync(uri, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (resp.StatusCode == HttpStatusCode.TooManyRequests ||
            (resp.StatusCode == HttpStatusCode.Forbidden &&
             resp.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0")))
            throw new HttpRequestException("GitHub API 暂时限流。", null, HttpStatusCode.TooManyRequests);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub API HTTP {(int)resp.StatusCode}");

        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = apiUrl == PreviewReleasesUrl ? SelectPublicPreview(doc.RootElement) : doc.RootElement;

        string? tag = GetString(root, "tag_name");
        if (string.IsNullOrWhiteSpace(tag)) return null;

        string htmlUrl = GetString(root, "html_url") ?? (AboutInfo.Repository + "/releases");
        ValidateUpdateUrl(htmlUrl, _allowLoopbackHttp);
        DateTimeOffset? published = TryGetDateTimeOffset(root, "published_at");
        string body = GetString(root, "body") ?? string.Empty;
        var notes = ParseMarkdownLines(body);

        string? zipUrl = null;
        string? zipSha = null;
        string? zipName = null;
        long? zipSize = null;
        string? installerUrl = null;
        string? installerName = null;
        var shaAssetUrls = new List<string>();

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                string name = GetString(asset, "name") ?? string.Empty;
                string dl = GetString(asset, "browser_download_url") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dl)) continue;

                if (name.Equals($"Stealth-{tag}-{_runtimeIdentifier}.zip", StringComparison.OrdinalIgnoreCase))
                {
                    if (zipUrl != null) throw new InvalidDataException("发行包名称不唯一。");
                    zipUrl = dl;
                    zipName = name;
                    string? digest = GetString(asset, "digest");
                    if (digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true && IsValidSha256Hex(digest[7..]))
                        zipSha = digest[7..];
                    if (asset.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long s) && s > 0) zipSize = s;
                }
                else if (name.EndsWith($"-{_runtimeIdentifier}.exe", StringComparison.OrdinalIgnoreCase) &&
                         name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                {
                    installerUrl = dl;
                    installerName = name;
                }
                else if (name.Contains("SHA256", StringComparison.OrdinalIgnoreCase))
                {
                    shaAssetUrls.Add(dl);
                }
            }
        }

        string? installerSha = null;
        if (shaAssetUrls.Count > 0 && (zipName != null && zipSha == null || installerName != null))
        {
            foreach (string shaUrl in shaAssetUrls)
            {
                try
                {
                    Uri sUri = ValidateUpdateUrl(shaUrl, _allowLoopbackHttp);
                    using var sResp = await _http.GetAsync(sUri, ct);
                    if (!sResp.IsSuccessStatusCode) continue;
                    string text = await sResp.Content.ReadAsStringAsync(ct);
                    if (zipSha == null && zipName != null) zipSha = ExtractSha256FromSums(text, zipName);
                    if (installerSha == null && installerName != null) installerSha = ExtractSha256FromSums(text, installerName);
                }
                catch (HttpRequestException) { }
            }
        }

        if (!string.IsNullOrWhiteSpace(zipUrl)) ValidateUpdateUrl(zipUrl, _allowLoopbackHttp);
        if (!string.IsNullOrWhiteSpace(installerUrl)) ValidateUpdateUrl(installerUrl, _allowLoopbackHttp);

        return new AppUpdateInfo(
            Version: tag.Trim(),
            NumericVersion: null,
            PublishedAtUtc: published,
            Notes: notes,
            ReleaseUrl: htmlUrl,
            RuntimeIdentifier: _runtimeIdentifier,
            PackageUrl: zipUrl,
            PackageSha256: zipSha,
            PackageSizeBytes: zipSize,
            InstallerUrl: installerUrl,
            InstallerSha256: installerSha,
            SourceName: "GitHub Releases");
    }

    internal static string? ExtractSha256FromSums(string content, string fileName)
    {
        if (string.IsNullOrWhiteSpace(content) || string.IsNullOrWhiteSpace(fileName)) return null;
        using var reader = new StringReader(content);
        string? match = null;
        while (reader.ReadLine() is { } line)
        {
            string trimmed = line.Trim();
            if (trimmed.Length < 66) continue;
            var parts = trimmed.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && IsValidSha256Hex(parts[0]))
            {
                string target = parts[1].TrimStart('*').Trim();
                if (!string.Equals(target, fileName, StringComparison.OrdinalIgnoreCase)) continue;
                if (match != null) return null;
                match = parts[0].ToLowerInvariant();
            }
        }
        return match;
    }

    private static IReadOnlyList<string> ParseNotes(JsonElement root)
    {
        if (root.TryGetProperty("notes", out var notesEl))
        {
            if (notesEl.ValueKind == JsonValueKind.Array)
            {
                var list = new List<string>();
                foreach (var item in notesEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } line)
                        list.Add(line.Trim());
                }
                return list;
            }
            if (notesEl.ValueKind == JsonValueKind.String)
                return ParseMarkdownLines(notesEl.GetString() ?? string.Empty);
        }
        return Array.Empty<string>();
    }

    private static IReadOnlyList<string> ParseMarkdownLines(string markdown)
    {
        var list = new List<string>();
        using var reader = new StringReader(markdown);
        while (reader.ReadLine() is { } raw)
        {
            string line = raw.Trim();
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
                line = line[2..].Trim();
            else if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                continue;
            line = Regex.Replace(line, @"\[([^\]]+)\]\([^)]+\)", "$1").Replace("**", "").Replace("`", "").Trim();
            if (line.Length > 0) list.Add(line);
            if (list.Count >= 12) break;
        }
        return list;
    }

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static DateTimeOffset? TryGetDateTimeOffset(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(prop.GetString(), out var dto) ? dto : null;

    private static string FormatDownloadText(long received, long? total)
    {
        double recMb = received / (1024.0 * 1024.0);
        if (total is > 0)
        {
            double totMb = total.Value / (1024.0 * 1024.0);
            int pct = (int)Math.Clamp(Math.Round(received * 100.0 / total.Value), 0, 100);
            return $"正在下载更新包… {recMb:F1} / {totMb:F1} MB ({pct}%)";
        }
        return $"正在下载更新包… {recMb:F1} MB";
    }

    private void ReportProgress(IProgress<AppUpdateProgress>? progress, string stage, long received, long? total, double fraction)
    {
        var snap = new AppUpdateProgress(stage, received, total, fraction);
        LastProgress = snap;
        StatusMessage = stage;
        progress?.Report(snap);
        NotifyStateChanged();
    }

    private void NotifyStateChanged()
    {
        try { StateChanged?.Invoke(); } catch { }
    }

    internal static void CleanupStaleStages(string updatesRoot, string? keepStageRoot)
    {
        if (!Directory.Exists(updatesRoot)) return;
        string? keepFull = string.IsNullOrWhiteSpace(keepStageRoot) ? null : Path.GetFullPath(keepStageRoot);
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(updatesRoot))
            {
                string name = Path.GetFileName(dir);
                if (!IsStageName(name))
                    continue;
                string full = Path.GetFullPath(dir);
                if (keepFull != null && full.Equals(keepFull, StringComparison.OrdinalIgnoreCase)) continue;
                TryDeleteDirectory(full);
            }
        }
        catch { }
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && SafeFileSystem.IsPlainPath(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    internal static bool IsStageName(string name) => name.Length == 18 &&
        name.StartsWith("stage-", StringComparison.Ordinal) && name[6..].All(Uri.IsHexDigit);
}
