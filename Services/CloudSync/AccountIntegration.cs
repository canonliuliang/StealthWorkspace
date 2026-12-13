#if DEBUG || CORE_VALIDATION
using System.Security.Cryptography;

namespace StealthWorkspace.Services.CloudSync;

// Invoked only from the isolated self-test executable. The test process reads
// synthetic messages written by loopback.mjs, never a user's real inbox.
internal static class AccountIntegration
{
    internal static async Task RunAsync(string root,Action<bool,string,string> check)
    {
        string? mailbox = Environment.GetEnvironmentVariable("STEALTH_TEST_MAILBOX");
        if (string.IsNullOrWhiteSpace(mailbox)) return;
        var endpoint = new Uri(File.ReadAllText(Path.Combine(mailbox,"url.txt")).Trim());
        if (endpoint.Scheme != "http" || endpoint.Host != "127.0.0.1" || endpoint.AbsolutePath != "/")
            throw new InvalidOperationException("Local test endpoint required.");
        string email = Guid.NewGuid().ToString("N")+"@example.invalid";
        const string password = "SyntheticVault#2026";
        var a = new VaultService(Path.Combine(root,"cloud2-a"));
        var extra = VaultSpaces.Reserve(a.GetVaultRootPath());
        var b = new VaultService(extra.Root);
        var c = new VaultService(Path.Combine(root,"cloud2-c"));
        await a.InitializeVaultAsync(password);
        var prefs = new SettingsService(a.GetVaultRootPath(),null,a);
        prefs.SetBookmarkWorkspace(false);
        var one = new CloudSyncService(a,prefs);
        var settingsB = new SettingsService(b.GetVaultRootPath(),null,b);
        var two = new CloudSyncService(b,settingsB);
        var three = new CloudSyncService(c);
        async Task<CloudSyncConfig> Login(CloudSyncService service)
        {
            var challenge = await CloudSyncService.RequestCodeAsync(email,endpoint.ToString(),default);
            if (!Guid.TryParseExact(challenge.Challenge.ChallengeId,"D",out _)) throw new InvalidOperationException();
            string digits = File.ReadAllText(Path.Combine(mailbox,challenge.Challenge.ChallengeId + ".txt"));
            return await service.VerifyMailboxAsync(challenge,digits,default);
        }
        void Verify(bool success, string name) => check(success, "account v2 " + name, "");
        var oldVault = new VaultService(Path.Combine(root,"old-protocol"));
        await oldVault.InitializeVaultAsync(password);
        var oldPrefs = new SettingsService(oldVault.GetVaultRootPath(),null,oldVault);
        oldPrefs.SetBookmarkWorkspace(false);
        oldPrefs.AddBookmark("Earlier bookmark","https://example.invalid/before-upgrade");
        var original = new CloudSyncService(oldVault,oldPrefs);
        string freshEmail = email;
        email = "upgrade-"+email;
        await original.RegisterAndSyncAsync(email,endpoint.ToString());
        var legacyDestination = new VaultService(Path.Combine(root,"legacy-recovery"));
        var previousClient = new CloudSyncService(legacyDestination);
        await previousClient.LoginAndRestoreNewDeviceAsync(email,password,endpoint.ToString());
        using var previousUnlock = legacyDestination.VerifyPassword(password);
        Verify(legacyDestination.ApplyUnlock(previousUnlock) && !previousClient.LoadProfile().Config.SyncEnabled &&
            legacyDestination.PrivateBookmarks().Items.Single().Title == "Earlier bookmark",
            "legacy recovery keeps the source intact and waits for consent");
        await previousClient.LogoutAsync();
        legacyDestination.Lock();
        var verifyOld = await Login(original);
        Verify(verifyOld.NeedsMigration && verifyOld.VaultBound && original.MatchesLocalVault(verifyOld),"previous account needs proof from its own vault");
        await original.AttachAccountAsync(verifyOld,default);
        Verify(original.LoadProfile().Config.Protocol==2 && (await original.SyncAsync()).Direction=="noop",
            "verified legacy account retains its catalog, revision and local consent");
        var oldRestored = new VaultService(Path.Combine(root,"old-restored"));
        var reopened = new CloudSyncService(oldRestored);
        await reopened.RestoreAccountAsync(await Login(reopened),password,null,default);
        using var oldUnlock = oldRestored.VerifyPassword(password);
        Verify(oldRestored.ApplyUnlock(oldUnlock) && oldRestored.PrivateBookmarks().Items.Single().Title=="Earlier bookmark",
            "new email login restores pre-upgrade data");
        Task? signOut = null;
        bool clearBlocked = false;
        void ExitDuringSync()
        {
            if (!original.IsSyncing || signOut != null) return;
            try { original.ClearHistory(); } catch (InvalidOperationException) { clearBlocked = true; }
            signOut = original.LogoutAsync();
        }
        original.StateChanged += ExitDuringSync;
        try { await original.SyncAsync(); }
        finally { original.StateChanged -= ExitDuringSync; }
        if (signOut != null) await signOut.WaitAsync(TimeSpan.FromSeconds(15));
        Verify(clearBlocked && signOut?.IsCompletedSuccessfully == true && !original.LoadProfile().Config.IsSignedIn,
            "logout queued during sync cannot resurrect a session");
        await reopened.LogoutAsync();
        oldVault.Lock();
        oldRestored.Lock();
        email = "media-" + freshEmail;
        var mediaOnly = new CloudSyncService(a,prefs);
        await mediaOnly.AttachAccountAsync(await Login(mediaOnly),default);
        prefs.AddBookmark("Local only", "https://example.invalid/private");
        bool rejected = false;
        try { await mediaOnly.ConfirmScopeAsync(false,false,default,bookmarks:false); }
        catch (InvalidOperationException) { rejected = true; }
        Verify(rejected && (await mediaOnly.GetOverviewAsync()).Revision == 0,"empty scope does not bind or upload");
        await mediaOnly.ConfirmScopeAsync(false,true,default,bookmarks:false);
        await mediaOnly.SyncAsync();
        var clean = new VaultService(Path.Combine(root,"media-only"));
        var reader = new CloudSyncService(clean);
        await reader.RestoreAccountAsync(await Login(reader),password,null,default);
        using var cleanUnlock = clean.VerifyPassword(password);
        Verify(clean.ApplyUnlock(cleanUnlock) && clean.PrivateBookmarks().Items.Count == 0 &&
            !reader.LoadProfile().Config.IncludeBookmarks && prefs.CurrentBookmarks.Count == 1,
            "initial media-only snapshot contains no private bookmarks");
        await reader.LogoutAsync();
        clean.Lock();
        await mediaOnly.LogoutAsync();
        prefs.RemoveBookmark("https://example.invalid/private");
        email = freshEmail;

        // The mail challenge goes only to our loopback server. A saved V1
        // profile must remain usable until the new profile is actually saved.
        var priorStore = new CloudSyncProfileStore(a,a.GetVaultRootPath());
        priorStore.Save(new CloudSyncPersistedProfile {
            LocalVaultIdentity = a.GetWebsiteAccountIdentity(),
            Config = new CloudSyncConfig { ServerUrl=CloudSyncConfig.LegacyServerUrl, Email=email,
                UserId="previous", SessionId="previous", AccessToken="fixture-only", Protocol=1, AutoSync=false }
        });
        var oldProfile = one.LoadProfile().Config;
        Verify(oldProfile.UsesPreviousService && oldProfile.SignInServer==CloudSyncConfig.DefaultServerUrl,
            "previous official profile offers a fresh email sign-in");
        var cfg = await Login(one);
        Verify(one.CurrentAccount().AccessToken=="fixture-only" && one.LoadProfile().Config.UsesPreviousService,
            "pending new mailbox verification never replaces a saved login");
        await one.AttachAccountAsync(cfg,default);
        var changed=one.LoadProfile().Config;
        Verify(changed.Protocol==2 && !changed.SyncEnabled && !changed.VaultBound && changed.Email==email &&
            changed.EffectiveServerUrl==endpoint.ToString().TrimEnd('/') && one.CurrentAccount().AccessToken!="fixture-only",
            "same mailbox switches services without carrying a legacy credential, binding a vault or starting a transfer");
        bool denied=false;
        try { await one.SyncAsync(); } catch (InvalidOperationException) { denied=true; }
        var initial=await one.GetOverviewAsync();
        Verify(denied && initial.Revision==0 && initial.Usage.TotalBytes==0 && initial.Usage.LimitBytes==100000000,
            "login alone never uploads and reports the 100 MB account quota");
        await one.RenameDeviceAsync("测试电脑 A",default);
        Verify((await one.GetOverviewAsync()).Devices[0].DeviceName=="测试电脑 A","device name reaches Worker");
        prefs.AddBookmark("Private entry", "https://example.invalid/first");
        string source=Path.Combine(root,"large-media.bin");
        byte[] payload=RandomNumberGenerator.GetBytes(27*1024*1024+61);
        await File.WriteAllBytesAsync(source,payload);
        Verify(await a.ImportFileAsync(source,false)!=null,"large fixture imported");
        if (cfg.Storage=="d1")
        {
            Verify(one.Estimate(cfg.MaxBlobBytes).TooLarge==1,"D1 preflight identifies oversized content");
            await one.ConfirmScopeAsync(true,false,default);
            Verify((await one.SyncAsync()).UploadedBlobs==0,"no media uploaded to D1 after opt-out");
            return;
        }
        await one.ConfirmScopeAsync(false,true,default);
        var push=await one.SyncAsync();
        Verify(push.UploadedBlobs==1 && push.Revision==1,"27 MiB encrypted transfer via R2 segments");
        var fresh = await Login(two);
        bool failed=false;
        try { await two.RestoreAccountAsync(fresh,"Wrong#Password123",null,default); }
        catch(HttpRequestException) { failed=true; }
        Verify(failed && !b.HasVault, "wrong vault proof cannot restore files");
        Verify(VaultSpaces.List(a.GetVaultRootPath()).Count==1,"failed restore is absent from vault selector");
        var pulled=await two.RestoreAccountAsync(fresh,password,null,default);
        Verify(pulled.DownloadedBlobs==1 && !b.IsUnlocked && !two.LoadProfile().Config.IsSignedIn,"restore remains locked");
        Verify(b.ApplyUnlock(b.VerifyPassword(password)) && b.VisibleItems.Count==1, "fresh credentials unlock restored vault");
        using (var stream=b.OpenDecryptedStream(b.VisibleItems.Single()))
            Verify(SHA256.HashData(stream).SequenceEqual(SHA256.HashData(payload)),"restored media bytes match");
        Verify(!two.LoadProfile().Config.SyncEnabled,"restore did not opt in to uploads");
        settingsB.SetBookmarkWorkspace(false);
        VaultSpaces.Select(a.GetVaultRootPath(),extra.Id);
        Verify(VaultSpaces.Resolve(a.GetVaultRootPath())==extra.Root && VaultSpaces.List(a.GetVaultRootPath()).Count==2,
            "verified independent vault is selectable");
        VaultSpaces.Select(a.GetVaultRootPath(),"");
        Verify(VaultSpaces.Resolve(a.GetVaultRootPath())==a.GetVaultRootPath(),"switch back preserves original root");
        bool invalidSpace=false;
        try { VaultSpaces.Select(a.GetVaultRootPath(),"../other"); } catch (IOException) {invalidSpace=true;}
        Verify(invalidSpace,"reject nonregistered vault paths");
        await two.ConfirmScopeAsync(true,true,default);
        Verify((await two.SyncAsync()).Direction=="noop","no redundant uploads after restore");
        prefs.AddBookmark("Second", "https://example.invalid/second");
        await one.SyncAsync();
        await two.SyncAsync();
        Verify(b.PrivateBookmarks().Items.Count==2,"remote metadata updates reuse R2 part list");
        const string firstUrl="https://example.invalid/first", secondUrl="https://example.invalid/second";
        Verify(prefs.RenameBookmark(firstUrl,"改名 A") && settingsB.RemoveBookmark(secondUrl),"independent offline edits");
        await one.SyncAsync();
        await two.SyncAsync();
        await one.SyncAsync();
        Verify(prefs.CurrentBookmarks.Count==1 && settingsB.CurrentBookmarks.Count==1 &&
            prefs.CurrentBookmarks.Single().Title=="改名 A" && settingsB.CurrentBookmarks.Single().Title=="改名 A",
            "concurrent rename and deletion converge without resurrection");
        prefs.RenameBookmark(firstUrl,"本机");
        settingsB.RenameBookmark(firstUrl,"另一台");
        var winner=await one.SyncAsync();
        bool conflicted=false;
        try {await two.SyncAsync();} catch(SyncConflictException){conflicted=true;}
        Verify(conflicted && two.LoadProfile().State.Conflict && settingsB.CurrentBookmarks.Single().Title=="另一台" &&
            (await one.GetOverviewAsync()).Revision==winner.Revision,"concurrent edits stop before either side is overwritten");
        await two.SyncAsync(CloudSyncMode.ForceDownload);
        Verify(settingsB.CurrentBookmarks.Single().Title=="本机" && !two.LoadProfile().State.Conflict,"explicit choice resolves conflict");
        await one.ConfirmScopeAsync(false,false,default);
        prefs.AddBookmark("Case","https://example.invalid/First");
        await one.SyncAsync();
        await two.SyncAsync();
        Verify(settingsB.CurrentBookmarks.Count==2 && b.VisibleItems.Count==1,"bookmark-only sync preserves remote media and URL case");
        bool prevented = false;
        try { await one.PreparePasswordChangeAsync(default); }
        catch (InvalidOperationException) { prevented = true; }
        Verify(prevented,"partial scope cannot strand previously uploaded media during rotation");
        await one.ConfirmScopeAsync(false,true,default,bookmarks:false);
        prefs.AddBookmark("Later","https://example.invalid/later");
        await a.SaveCollectionAsync("跨设备相册",[a.VisibleItems.Single().Id]);
        await one.SyncAsync();
        await two.SyncAsync();
        Verify(settingsB.CurrentBookmarks.Count == 2 && b.VisibleItems.Single().CollectionNames?.Contains("跨设备相册") == true,
            "media-only updates retain earlier remote bookmarks without sending new links");
        settingsB.RenameBookmark(firstUrl,"来自云端");
        await two.SyncAsync();
        await one.SyncAsync();
        Verify(prefs.CurrentBookmarks.Count == 3 && prefs.CurrentBookmarks.Any(x => x.Title == "本机"),
            "disabled bookmark scope ignores incoming changes");
        prevented = false;
        try { await one.PreparePasswordChangeAsync(default); } catch (InvalidOperationException) { prevented = true; }
        Verify(prevented,"partial scope cannot strand earlier links during rotation");
        await one.ConfirmScopeAsync(false,true,default);
        await one.SyncAsync();
        await two.SyncAsync();
        Verify(prefs.CurrentBookmarks.Any(x => x.Title == "来自云端") && settingsB.CurrentBookmarks.Any(x => x.Title == "Later"),
            "opting back in reconciles both pending edits against the last shared revision");
        var devices=await one.GetOverviewAsync();
        await one.RevokeDeviceSessionAsync(devices.Devices.Single(d=>!d.IsCurrent).SessionId);
        bool revoked=false;
        try{await two.GetOverviewAsync();}catch(UnauthorizedAccessException){revoked=true;}
        Verify(revoked && two.LoadProfile().State.SessionRevoked,"revoked device stops syncing");
        await two.AttachAccountAsync(await Login(two),default);
        Verify(!two.LoadProfile().State.SessionRevoked && two.LoadProfile().Config.SyncEnabled,"relogin keeps consent for same vault");
        var previous=await one.PreparePasswordChangeAsync(default) ?? throw new InvalidOperationException("Expected connected vault");
        try
        {
            await a.ChangeMasterPasswordAsync("Updated#Password2026",a.VerifyPassword(password));
            using var interrupted = new CancellationTokenSource();
            interrupted.Cancel();
            try { await one.RotateCloudPasswordAsync(previous,interrupted.Token); }
            catch(OperationCanceledException) { }
            bool noOverwrite=false;
            try {await one.SyncAsync();} catch(InvalidOperationException){noOverwrite=true;}
            Verify(noOverwrite && one.LoadProfile().Config.PasswordPending,"interrupted password update suspends normal sync");
            bool wrongOld=false;
            try {await one.RetryRotationAsync("BadOldPassword#2026",default);}catch(HttpRequestException){wrongOld=true;}
            Verify(wrongOld && one.LoadProfile().Config.PasswordPending,"retry verifies original password before uploading");
            await one.RetryRotationAsync(password,default);
            Verify(!one.LoadProfile().Config.PasswordPending,"retry commits new key and directory together");
        }
        finally { CryptographicOperations.ZeroMemory(previous); }
        await three.RestoreAccountAsync(await Login(three),"Updated#Password2026",null,default);
        Verify(c.ApplyUnlock(c.VerifyPassword("Updated#Password2026")) && c.VisibleItems.Count==1,"atomic password rotation preserves media");
        await one.LogoutAsync();
        Verify(!one.LoadProfile().Config.IsSignedIn && a.VisibleItems.Count==1,"logout preserves local files");
    }
}
#endif
