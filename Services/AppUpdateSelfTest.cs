using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using StealthWorkspace.Services.CloudSync;

namespace StealthWorkspace.Services;

internal static class AppUpdateSelfTest
{
    internal static async Task RunAsync(string testRoot, Action<bool, string, string> report)
    {
        // 1. Version comparison
        report(
            AppUpdateVersion.Compare("RC3.4.0", "RC3.3.1") > 0 &&
            AppUpdateVersion.Compare("RC3.10.0", "RC3.4.0") > 0 &&
            AppUpdateVersion.Compare("RC3.4.0", "RC3.4.0 (Preview)") == 0 &&
            AppUpdateVersion.Compare("RC3.4.0", "0.3.4.0") == 0 &&
            AppUpdateVersion.Compare("1.0.0", "RC9.9.9") > 0 &&
            AppUpdateVersion.Compare("RC3.3.1", "RC3.4.0") < 0,
            "AppUpdateVersion orders RC, Preview, numeric and release tags accurately",
            string.Empty);

        // 2. HTTPS and URL validation guard
        bool rejectedRemoteHttp = ThrowsInvalidData(() => AppUpdateService.ValidateUpdateUrl("http://example.com/update.zip", allowLoopbackHttp: true));
        bool rejectedCreds = ThrowsInvalidData(() => AppUpdateService.ValidateUpdateUrl("https://user:pass@example.com/update.zip", allowLoopbackHttp: false));
        bool rejectedLoopbackInProd = ThrowsInvalidData(() => AppUpdateService.ValidateUpdateUrl("http://127.0.0.1:9999/latest.json", allowLoopbackHttp: false));
        bool allowedHttps = AppUpdateService.ValidateUpdateUrl("https://github.com/canonliuliang/StealthWorkspace/releases", allowLoopbackHttp: false).Scheme == "https";
        bool allowedLoopbackInTest = AppUpdateService.ValidateUpdateUrl("http://127.0.0.1:9999/latest.json", allowLoopbackHttp: true).IsLoopback;
        report(rejectedRemoteHttp && rejectedCreds && rejectedLoopbackInProd && allowedHttps && allowedLoopbackInTest,
            "AppUpdateService enforces HTTPS and rejects embedded credentials or non-HTTPS remote URLs",
            string.Empty);
        const string origin = "https://updates.stealthworkspace.win";
        report(AppUpdateService.ValidateUpdateUrl(AppUpdateService.DefaultFeedUrl).AbsoluteUri == origin + "/v1/updates/latest.json" &&
               AppUpdateService.ValidateUpdateUrl(origin + "/v1/updates/download/win-arm64").Host == "updates.stealthworkspace.win" &&
               AppUpdateService.ValidateUpdateUrl(origin + "/v1/updates/installer/win-x64").Host == "updates.stealthworkspace.win" &&
               ThrowsInvalidData(() => AppUpdateService.ValidateUpdateUrl(CloudSyncConfig.LegacyServerUrl + "/v1/updates/latest.json")) &&
               ThrowsInvalidData(() => AppUpdateService.ValidateUpdateUrl(CloudSyncConfig.DefaultServerUrl + "/v1/updates/latest.json")) &&
               ThrowsInvalidData(() => AppUpdateService.ValidateUpdateUrl(origin + ".invalid/v1/updates/latest.json")) &&
               ThrowsInvalidData(() => AppUpdateService.ValidateUpdateUrl(origin + "/v1/updates/download/win-x86")) &&
               ThrowsInvalidData(() => AppUpdateService.ValidateUpdateUrl(origin + "/v1/updates/latest.json?redirect=1")) &&
               ThrowsInvalidData(() => AppUpdateService.ValidateUpdateUrl(origin + "/v2/auth/code")),
            "Only the dedicated update origin and known feed, ZIP and installer paths are accepted", string.Empty);

        // 3. SHA256SUMS parsing
        string fakeHash = new string('a', 64);
        string sums = $"{fakeHash}  Stealth-RC3.5.0-win-arm64.zip\n{new string('b', 64)} *Stealth-RC3.5.0-win-x64.zip\n";
        report(
            AppUpdateService.ExtractSha256FromSums(sums, "Stealth-RC3.5.0-win-arm64.zip") == fakeHash &&
            AppUpdateService.ExtractSha256FromSums(sums, "Stealth-RC3.5.0-win-x64.zip") == new string('b', 64) &&
            AppUpdateService.ExtractSha256FromSums(sums, "other.zip") == null &&
            AppUpdateService.ExtractSha256FromSums(sums + sums, "Stealth-RC3.5.0-win-arm64.zip") == null &&
            AppUpdateService.ExtractSha256FromSums(fakeHash + "  dir/other.zip", "other.zip") == null,
            "AppUpdateService parses standard and binary-marked SHA256SUMS entries",
            string.Empty);

        // 4. Loopback HTTP update feed, SHA-256 verification, security rejections, and GitHub fallback
        string updateWork = Path.Combine(testRoot, "app-update-selftest");
        Directory.CreateDirectory(updateWork);

        byte[] goodZip = BuildZipBytes(new Dictionary<string, byte[]>
        {
            ["StealthWorkspace.exe"] = Encoding.UTF8.GetBytes("NEW-EXE-RC3.5.0"),
            ["StealthWorkspace.dll"] = Encoding.UTF8.GetBytes("NEW-DLL-RC3.5.0"),
            ["StealthWorkspace.deps.json"] = Encoding.UTF8.GetBytes("{}"),
            ["StealthWorkspace.runtimeconfig.json"] = Encoding.UTF8.GetBytes("{}"),
            ["StealthWorkspace.pri"] = Encoding.UTF8.GetBytes("PRI"),
            ["Assets/AppIcon.ico"] = Encoding.UTF8.GetBytes("ICO"),
            ["extra-new-file.txt"] = Encoding.UTF8.GetBytes("NEW-EXTRA"),
            ["build-manifest.json"] = Encoding.UTF8.GetBytes("{\"productVersion\":\"RC3.5.0\",\"runtimeIdentifier\":\"win-arm64\"}")
        });
        string goodSha = Convert.ToHexString(SHA256.HashData(goodZip)).ToLowerInvariant();
        await CheckOfficialOriginsAsync(updateWork, goodZip, goodSha, report);

        string unsignedIdentityFixture = Path.Combine(updateWork, "missing-identity.zip");
        File.WriteAllBytes(unsignedIdentityFixture, goodZip);
        using (var archive = ZipFile.Open(unsignedIdentityFixture, ZipArchiveMode.Update))
            archive.GetEntry("build-manifest.json")!.Delete();
        report(ThrowsInvalidData(() => AppUpdateService.SafeExtractAndValidateZip(unsignedIdentityFixture,
                Path.Combine(updateWork, "missing-identity"), "RC3.5.0", "win-arm64")),
            "An otherwise complete package requires an explicit build identity", string.Empty);
        report(AppSelfUpdater.IsProtectedUserDataRelativePath("cloud_sync.dat.bak") &&
               AppSelfUpdater.IsProtectedUserDataRelativePath("unlock-state.dat") &&
               !AppUpdateService.IsStageName("stage-") && AppUpdateService.IsStageName("stage-0123456789ab") &&
               ThrowsInvalidData(() => AppUpdateService.ValidateUpdateUrl("https://example.invalid/update.zip")),
            "Install paths protect credential state and updates accept only designated sources", string.Empty);

        byte[] traversalZip = BuildZipBytes(new Dictionary<string, byte[]>
        {
            ["../evil.txt"] = Encoding.UTF8.GetBytes("escape"),
            ["StealthWorkspace.exe"] = Encoding.UTF8.GetBytes("x")
        });
        string traversalSha = Convert.ToHexString(SHA256.HashData(traversalZip)).ToLowerInvariant();

        byte[] privateDataZip = BuildZipBytes(new Dictionary<string, byte[]>
        {
            ["WorkspaceData/system_catalog.dat"] = Encoding.UTF8.GetBytes("overwrite"),
            ["StealthWorkspace.exe"] = Encoding.UTF8.GetBytes("x"),
            ["StealthWorkspace.dll"] = Encoding.UTF8.GetBytes("x"),
            ["StealthWorkspace.deps.json"] = Encoding.UTF8.GetBytes("{}"),
            ["StealthWorkspace.runtimeconfig.json"] = Encoding.UTF8.GetBytes("{}"),
            ["StealthWorkspace.pri"] = Encoding.UTF8.GetBytes("x"),
            ["Assets/AppIcon.ico"] = Encoding.UTF8.GetBytes("x")
        });
        string privateDataSha = Convert.ToHexString(SHA256.HashData(privateDataZip)).ToLowerInvariant();

        byte[] wrongArchZip = BuildZipBytes(new Dictionary<string, byte[]>
        {
            ["StealthWorkspace.exe"] = Encoding.UTF8.GetBytes("x"),
            ["StealthWorkspace.dll"] = Encoding.UTF8.GetBytes("x"),
            ["StealthWorkspace.deps.json"] = Encoding.UTF8.GetBytes("{}"),
            ["StealthWorkspace.runtimeconfig.json"] = Encoding.UTF8.GetBytes("{}"),
            ["StealthWorkspace.pri"] = Encoding.UTF8.GetBytes("x"),
            ["Assets/AppIcon.ico"] = Encoding.UTF8.GetBytes("x"),
            ["build-manifest.json"] = Encoding.UTF8.GetBytes("{\"productVersion\":\"RC3.5.0\",\"runtimeIdentifier\":\"win-x64\"}")
        });
        string wrongArchSha = Convert.ToHexString(SHA256.HashData(wrongArchZip)).ToLowerInvariant();

        int port = ReservePort();
        string baseUrl = $"http://127.0.0.1:{port}";
        bool primaryReturns404 = false;
        bool officialDigestMissing = false;
        string officialSha = goodSha;

        using var listener = new HttpListener();
        listener.Prefixes.Add(baseUrl + "/");
        listener.Start();

        using var serverCts = new CancellationTokenSource();
        Task serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                try
                {
                    string path = ctx.Request.Url?.AbsolutePath ?? "/";
                    if (path == "/v1/updates/latest.json")
                    {
                        if (primaryReturns404)
                        {
                            ctx.Response.StatusCode = 404;
                            ctx.Response.Close();
                            continue;
                        }
                        string manifest = JsonSerializer.Serialize(new
                        {
                            version = "RC3.5.0",
                            numericVersion = "0.3.5.0",
                            publishedAtUtc = "2026-12-06T00:00:00Z",
                            notes = new[] { "正式安装包", "内置原子热更新" },
                            releaseUrl = baseUrl + "/release",
                            packages = new Dictionary<string, object>
                            {
                                ["win-arm64"] = new
                                {
                                    url = baseUrl + "/pkg/good.zip",
                                    sha256 = goodSha,
                                    sizeBytes = goodZip.Length
                                }
                            }
                        });
                        WriteResponse(ctx.Response, 200, "application/json", Encoding.UTF8.GetBytes(manifest));
                    }
                    else if (path is "/github/latest" or "/github/tags/RC3.5.0")
                    {
                        string gh = JsonSerializer.Serialize(new
                        {
                            tag_name = "RC3.5.0",
                            html_url = baseUrl + "/release",
                            published_at = "2026-12-06T00:00:00Z",
                            body = "- Fallback item one\n- Fallback item two",
                            assets = new object[]
                            {
                                new { name = "Stealth-RC3.5.0-win-arm64.zip", browser_download_url = baseUrl + "/pkg/good.zip", size = goodZip.Length },
                                new { name = "SHA256SUMS.txt", browser_download_url = baseUrl + "/pkg/SHA256SUMS.txt", size = 128 }
                            }
                        });
                        WriteResponse(ctx.Response, 200, "application/json", Encoding.UTF8.GetBytes(gh));
                    }
                    else if (path == "/pkg/SHA256SUMS.txt")
                    {
                        WriteResponse(ctx.Response, 200, "text/plain", Encoding.ASCII.GetBytes(officialDigestMissing ? "" : $"{officialSha}  Stealth-RC3.5.0-win-arm64.zip\n"));
                    }
                    else if (path == "/pkg/good.zip")
                    {
                        WriteResponse(ctx.Response, 200, "application/zip", goodZip);
                    }
                    else if (path == "/pkg/traversal.zip")
                    {
                        WriteResponse(ctx.Response, 200, "application/zip", traversalZip);
                    }
                    else if (path == "/pkg/private.zip")
                    {
                        WriteResponse(ctx.Response, 200, "application/zip", privateDataZip);
                    }
                    else if (path == "/pkg/wrongarch.zip")
                    {
                        WriteResponse(ctx.Response, 200, "application/zip", wrongArchZip);
                    }
                    else if (path == "/pkg/proxy-502.zip")
                    {
                        ctx.Response.StatusCode = 502;
                        ctx.Response.Close();
                    }
                    else
                    {
                        ctx.Response.StatusCode = 404;
                        ctx.Response.Close();
                    }
                }
                catch
                {
                    try { ctx.Response.Abort(); } catch { }
                }
            }
        });

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            string updatesRoot = Path.Combine(updateWork, "updates-stage");
            var svc = new AppUpdateService(
                http,
                baseUrl + "/v1/updates/latest.json",
                baseUrl + "/github/latest",
                currentVersion: "RC3.4.0",
                runtimeIdentifier: "win-arm64",
                updatesRoot: updatesRoot,
                allowLoopbackHttp: true);

            // Check custom feed
            var check = await svc.CheckForUpdatesAsync();
            report(check.UpdateAvailable && check.Latest?.Version == "RC3.5.0" && check.Latest.CanAutoApply && check.Latest.Notes.Count == 2,
                "AppUpdateService checks custom feed and resolves runtime package",
                string.Empty);

            // SHA-256 mismatch rejection
            var badShaInfo = check.Latest! with { PackageSha256 = new string('0', 64) };
            bool shaRejected = false;
            try { await svc.DownloadAndStageUpdateAsync(badShaInfo); }
            catch (InvalidDataException) { shaRejected = true; }
            report(shaRejected && (!Directory.Exists(updatesRoot) || Directory.GetDirectories(updatesRoot).Length == 0),
                "AppUpdateService rejects tampered SHA-256 download and removes staging directory",
                string.Empty);

            // Path traversal ZIP rejection
            var traversalInfo = check.Latest! with { PackageUrl = baseUrl + "/pkg/traversal.zip", PackageSha256 = traversalSha };
            bool traversalRejected = false;
            officialSha = traversalSha;
            try { await svc.DownloadAndStageUpdateAsync(traversalInfo); }
            catch (InvalidDataException) { traversalRejected = true; }
            report(traversalRejected && !File.Exists(Path.Combine(updatesRoot, "evil.txt")),
                "AppUpdateService rejects ZIP path traversal entries",
                string.Empty);

            // Private user data path inside ZIP rejection
            var privateInfo = check.Latest! with { PackageUrl = baseUrl + "/pkg/private.zip", PackageSha256 = privateDataSha };
            bool privateRejected = false;
            officialSha = privateDataSha;
            try { await svc.DownloadAndStageUpdateAsync(privateInfo); }
            catch (InvalidDataException) { privateRejected = true; }
            report(privateRejected, "AppUpdateService rejects ZIP attempting to write WorkspaceData", string.Empty);

            // Architecture mismatch rejection
            var archInfo = check.Latest! with { PackageUrl = baseUrl + "/pkg/wrongarch.zip", PackageSha256 = wrongArchSha };
            bool archRejected = false;
            officialSha = wrongArchSha;
            try { await svc.DownloadAndStageUpdateAsync(archInfo); }
            catch (InvalidDataException) { archRejected = true; }
            report(archRejected, "AppUpdateService rejects ZIP with mismatched runtimeIdentifier", string.Empty);

            // Valid download + verify + extract
            officialSha = goodSha;
            officialDigestMissing = true;
            bool independentDigestRequired = false;
            try { await svc.DownloadAndStageUpdateAsync(check.Latest!); }
            catch (InvalidDataException) { independentDigestRequired = true; }
            officialDigestMissing = false;
            report(independentDigestRequired && svc.StagedUpdate == null,
                "Automatic update requires an independently verified official release digest", string.Empty);
            var staged = await svc.DownloadAndStageUpdateAsync(check.Latest!);
            bool stagedOk = svc.State == AppUpdateState.ReadyToRestart &&
                            File.ReadAllText(Path.Combine(staged.AppDirectory, "StealthWorkspace.exe")) == "NEW-EXE-RC3.5.0" &&
                            !File.Exists(staged.PackageZipPath);
            report(stagedOk, "AppUpdateService downloads, verifies SHA-256, extracts and stages update cleanly", string.Empty);

            // Fallback to GitHub Releases when primary feed returns 404
            primaryReturns404 = true;
            var fallbackSvc = new AppUpdateService(
                http,
                baseUrl + "/v1/updates/latest.json",
                baseUrl + "/github/latest",
                currentVersion: "RC3.4.0",
                runtimeIdentifier: "win-arm64",
                updatesRoot: Path.Combine(updateWork, "fallback-stage"),
                allowLoopbackHttp: true);
            var fallbackCheck = await fallbackSvc.CheckForUpdatesAsync();
            report(fallbackCheck.UpdateAvailable && fallbackCheck.Latest?.SourceName == "GitHub Releases" &&
                   fallbackCheck.Latest.CanAutoApply && fallbackCheck.Latest.PackageSha256 == goodSha,
                "AppUpdateService falls back to GitHub Releases API and loads SHA256SUMS.txt",
                string.Empty);

            // One-click update flow (check + download + verify + extract in one call) + directUrl failover on proxy 502
            primaryReturns404 = false;
            var oneClickSvc = new AppUpdateService(
                http,
                baseUrl + "/v1/updates/latest.json",
                baseUrl + "/github/latest",
                currentVersion: "RC3.4.0",
                runtimeIdentifier: "win-arm64",
                updatesRoot: Path.Combine(updateWork, "oneclick-stage"),
                allowLoopbackHttp: true);
            var oneClickRes = await oneClickSvc.OneClickUpdateAsync();
            report(oneClickRes.Status == OneClickUpdateStatus.ReadyToApply &&
                   oneClickRes.Staged != null &&
                   File.ReadAllText(Path.Combine(oneClickRes.Staged.AppDirectory, "StealthWorkspace.exe")) == "NEW-EXE-RC3.5.0",
                "AppUpdateService OneClickUpdateAsync checks, downloads, verifies and stages in a single step",
                string.Empty);

            var upToDateSvc = new AppUpdateService(
                http,
                baseUrl + "/v1/updates/latest.json",
                baseUrl + "/github/latest",
                currentVersion: "RC3.5.0",
                runtimeIdentifier: "win-arm64",
                updatesRoot: Path.Combine(updateWork, "uptodate-stage"),
                allowLoopbackHttp: true);
            var upToDateRes = await upToDateSvc.OneClickUpdateAsync();
            report(upToDateRes.Status == OneClickUpdateStatus.UpToDate && upToDateRes.Staged == null,
                "AppUpdateService OneClickUpdateAsync reports UpToDate when already on latest version",
                string.Empty);

            var failoverInfo = check.Latest! with
            {
                PackageUrl = baseUrl + "/pkg/proxy-502.zip",
                DirectPackageUrl = baseUrl + "/pkg/good.zip",
                PackageSha256 = goodSha
            };
            var failoverSvc = new AppUpdateService(
                http,
                baseUrl + "/v1/updates/latest.json",
                baseUrl + "/github/latest",
                currentVersion: "RC3.4.0",
                runtimeIdentifier: "win-arm64",
                updatesRoot: Path.Combine(updateWork, "failover-stage"),
                allowLoopbackHttp: true);
            var failoverStaged = await failoverSvc.DownloadAndStageUpdateAsync(failoverInfo);
            report(failoverSvc.State == AppUpdateState.ReadyToRestart &&
                   File.ReadAllText(Path.Combine(failoverStaged.AppDirectory, "StealthWorkspace.exe")) == "NEW-EXE-RC3.5.0",
                "AppUpdateService fails over to DirectPackageUrl when primary proxy returns HTTP 502",
                string.Empty);

            // 5. Native C# Self-Updater atomic swap, portable WorkspaceData preservation, and rollback
            string targetDir = Path.Combine(updateWork, "installed-app");
            Directory.CreateDirectory(Path.Combine(targetDir, "Assets"));
            Directory.CreateDirectory(Path.Combine(targetDir, "WorkspaceData", "MediaVault"));
            File.WriteAllText(Path.Combine(targetDir, "StealthWorkspace.exe"), "OLD-EXE-RC3.4.0");
            File.WriteAllText(Path.Combine(targetDir, "StealthWorkspace.dll"), "OLD-DLL-RC3.4.0");
            File.WriteAllText(Path.Combine(targetDir, "Assets", "AppIcon.ico"), "ICO");
            File.WriteAllText(Path.Combine(targetDir, "WorkspaceData", "system_catalog.dat"), "USER-VAULT-DATA");
            File.WriteAllText(Path.Combine(targetDir, "WorkspaceData", "MediaVault", "secret.svault"), "ENCRYPTED-BLOB");

            // Rollback test (verifyCallback returns false)
            string rollbackBackup = Path.Combine(updateWork, "backup-rollback");
            bool failedSwap = AppSelfUpdater.ApplyDirectorySwap(
                staged.AppDirectory,
                targetDir,
                rollbackBackup,
                verifyCallback: () => false,
                out string? rollbackErr);
            bool rolledBackCleanly = !failedSwap &&
                                     !string.IsNullOrEmpty(rollbackErr) &&
                                     File.ReadAllText(Path.Combine(targetDir, "StealthWorkspace.exe")) == "OLD-EXE-RC3.4.0" &&
                                     File.ReadAllText(Path.Combine(targetDir, "StealthWorkspace.dll")) == "OLD-DLL-RC3.4.0" &&
                                     !File.Exists(Path.Combine(targetDir, "extra-new-file.txt")) &&
                                     File.ReadAllText(Path.Combine(targetDir, "WorkspaceData", "system_catalog.dat")) == "USER-VAULT-DATA" &&
                                     File.ReadAllText(Path.Combine(targetDir, "WorkspaceData", "MediaVault", "secret.svault")) == "ENCRYPTED-BLOB" &&
                                     !Directory.Exists(rollbackBackup);
            report(rolledBackCleanly, "AppSelfUpdater rolls back failed update atomically while preserving WorkspaceData", string.Empty);

            // Successful atomic swap
            string okBackup = Path.Combine(updateWork, "backup-ok");
            bool okSwap = AppSelfUpdater.ApplyDirectorySwap(
                staged.AppDirectory,
                targetDir,
                okBackup,
                verifyCallback: () => true,
                out string? okErr);
            bool swappedCleanly = okSwap &&
                                  okErr == null &&
                                  File.ReadAllText(Path.Combine(targetDir, "StealthWorkspace.exe")) == "NEW-EXE-RC3.5.0" &&
                                  File.ReadAllText(Path.Combine(targetDir, "StealthWorkspace.dll")) == "NEW-DLL-RC3.5.0" &&
                                  File.ReadAllText(Path.Combine(targetDir, "extra-new-file.txt")) == "NEW-EXTRA" &&
                                  File.ReadAllText(Path.Combine(targetDir, "WorkspaceData", "system_catalog.dat")) == "USER-VAULT-DATA" &&
                                  File.ReadAllText(Path.Combine(targetDir, "WorkspaceData", "MediaVault", "secret.svault")) == "ENCRYPTED-BLOB" &&
                                  !Directory.Exists(okBackup);
            report(swappedCleanly, "AppSelfUpdater swaps updated program files atomically and preserves portable WorkspaceData", string.Empty);
        }
        finally
        {
            serverCts.Cancel();
            try { listener.Stop(); } catch { }
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    // Exercise the production URI policy without any outbound connections or real user data.
    private sealed class FixtureHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }

    private static async Task CheckOfficialOriginsAsync(string root, byte[] zip, string digest, Action<bool, string, string> report)
    {
        const string download = AboutInfo.Repository + "/releases/download/RC3.5.0/";
        const string name = "Stealth-RC3.5.0-win-arm64.zip";
        const string proxy = "https://updates.stealthworkspace.win/v1/updates/download/win-arm64";
        const string tagApi = "https://api.github.com/repos/canonliuliang/StealthWorkspace/releases/tags/RC3.5.0";
        bool cloudAvailable = false, quota = false, badDigest = false;
        int independentChecks = 0;
        object Release(string tag, bool draft = false, bool uploading = false)
        {
            object Asset(string file, bool pending = false) => new
            {
                name = file, state = pending ? "starter" : "uploaded",
                browser_download_url = $"{AboutInfo.Repository}/releases/download/{tag}/{file}",
                digest = "sha256:" + (badDigest ? new string('0', 64) : digest), size = zip.Length
            };
            return new
            {
                tag_name = tag, html_url = $"{AboutInfo.Repository}/releases/tag/{tag}", draft, prerelease = true,
                published_at = "2026-12-19T00:00:00Z",
                assets = new[] { Asset($"Stealth-{tag}-win-arm64.zip"), Asset($"Stealth-{tag}-win-x64.zip"), Asset("SHA256SUMS.txt", uploading) }
            };
        }
        static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
        using var http = new HttpClient(new FixtureHandler(request =>
        {
            if (request.Headers.Authorization != null || request.Headers.Contains("Cookie"))
                throw new InvalidOperationException("Update requests must use public data only.");
            switch (request.RequestUri!.AbsoluteUri)
            {
                case AppUpdateService.DefaultFeedUrl:
                    return cloudAvailable ? Json(new
                    {
                        version = "RC3.5.0", releaseUrl = AboutInfo.Repository + "/releases/tag/RC3.5.0",
                        packages = new Dictionary<string, object> { ["win-arm64"] = new
                            { url = proxy, directUrl = download + name, sha256 = digest, sizeBytes = zip.Length } }
                    }) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                case AppUpdateService.PreviewReleasesUrl:
                    return Json(new[] { Release("RC3.7.0", draft: true), Release("RC3.6.0", uploading: true),
                        Release("RC3.3.0"), Release("RC3.5.0"), Release("RC3.4.0") });
                case proxy:
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) };
                case tagApi:
                    if (!quota) return Json(Release("RC3.5.0"));
                    var exhausted = new HttpResponseMessage(HttpStatusCode.Forbidden);
                    exhausted.Headers.Add("X-RateLimit-Remaining", "0");
                    return exhausted;
                case download + "SHA256SUMS.txt":
                    independentChecks++;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{digest}  {name}\n") };
                default: throw new InvalidOperationException("Unexpected outbound update request.");
            }
        }));
        AppUpdateService Service(string folder) => new(http, AppUpdateService.DefaultFeedUrl, AppUpdateService.GitHubLatestReleaseUrl,
            "RC3.4.0", "win-arm64", Path.Combine(root, folder), allowLoopbackHttp: false);
        var fallback = await Service("release-list").CheckForUpdatesAsync();
        report(fallback.UpdateAvailable && fallback.Latest?.Version == "RC3.5.0" && fallback.Latest.PackageUrl == download + name,
            "Preview fallback skips drafts and incomplete releases and selects the newest complete build", string.Empty);
        cloudAvailable = badDigest = true;
        var mismatch = Service("mismatch");
        bool rejected = false;
        try { await mismatch.OneClickUpdateAsync(); } catch (InvalidDataException) { rejected = true; }
        report(rejected && independentChecks == 0 && mismatch.StagedUpdate == null,
            "An official asset mismatch cannot fall through to a second checksum source", string.Empty);
        badDigest = false;
        quota = true;
        var verified = await Service("limited").OneClickUpdateAsync();
        report(verified.Status == OneClickUpdateStatus.ReadyToApply && verified.Latest?.PackageUrl == proxy && independentChecks == 1,
            "New origin still requires an independent official checksum when the GitHub API is rate limited", string.Empty);
    }

    private static bool ThrowsInvalidData(Action action)
    {
        try { action(); return false; }
        catch (InvalidDataException) { return true; }
    }

    private static byte[] BuildZipBytes(Dictionary<string, byte[]> files)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
                using var s = entry.Open();
                s.Write(content, 0, content.Length);
            }
        }
        return ms.ToArray();
    }

    private static int ReservePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private static void WriteResponse(HttpListenerResponse response, int status, string contentType, byte[] body)
    {
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength64 = body.Length;
        response.OutputStream.Write(body, 0, body.Length);
        response.Close();
    }
}
