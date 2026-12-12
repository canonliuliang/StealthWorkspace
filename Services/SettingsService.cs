using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace StealthWorkspace.Services;

public class BookmarkItem
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SyncId { get; init; }

    // Older copies have no identifier. Derive the same id on every device until the
    // first edit persists it. URL paths and query strings are case-sensitive.
    internal string StableId => Guid.TryParseExact(SyncId,"N",out var id) && id != Guid.Empty
        ? id.ToString("N") : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            FolderId + "\n" + Url + "\n" + Position?.ToString(System.Globalization.CultureInfo.InvariantCulture))))[..32].ToLowerInvariant();

    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayHost => Uri.TryCreate(Url, UriKind.Absolute, out var uri) ? uri.IdnHost : string.Empty;
    public string FolderId { get; init; } = "";
    public int? Position { get; init; }
    internal bool ContainsLoginInfo => Url.Contains('@') && Uri.TryCreate(Url, UriKind.Absolute, out var uri) && uri.UserInfo.Length != 0;
    public override string ToString() => string.IsNullOrWhiteSpace(Title) ? Url : Title;
    public string Title { get; set; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public class AppSettingsData
{
    // Appearance
    public string AppTheme { get; set; } = "Dark";
    public string DefaultStartPage { get; set; } = "browser";
    public bool BrowserFirstExperience { get; set; }
    public string BookmarkDestination { get; set; } = "tab";
    public bool ActivateNewBrowserTabs { get; set; }
    public bool IsCompactNav { get; set; } = false;
    public bool MediaFolderView { get; set; }

    // Security & Vault
    public bool DisplayAffinityProtected { get; set; } = true;
    public bool TaskbarPeekExcluded { get; set; } = true;
    public int AutoLockMinutes { get; set; } = 5;
    public int ShredPasses { get; set; } = 3;
    public bool ClearClipboardOnLock { get; set; } = true;

    // Boss Key
    public bool BossKeyEnabled { get; set; } = true;
    public int BossKeyAction { get; set; } = 0; // 0 and historical 1 minimize after lock; 2 shows the cover after lock.
    public bool MuteOnBossKey { get; set; } = true;

    // Browser Privacy
    public string SearchEngine { get; set; } = "DuckDuckGo";
    public bool EncryptBrowserDownloads { get; set; } = true;
    public bool RememberDownloadSite { get; set; } = true;
    public bool BlockCamera { get; set; } = true;
    public bool BlockMicrophone { get; set; } = true;
    public bool BlockGeolocation { get; set; } = true;
    public bool BlockNotifications { get; set; } = true;
    // Legacy serialized preference, retained for old settings files. Sessions are
    // now always cleared on lock/exit; page navigation retains the current session.
    public bool AutoBurnOnExit { get; set; } = true;

    // Private bookmarks are serialized only inside the password-protected catalog.
    public ImmutableList<BookmarkItem> Bookmarks { get; set; } = [];
    public ImmutableList<BookmarkFolder> BookmarkFolders { get; set; } = [];

    internal AppSettingsData WithBookmarks(ImmutableList<BookmarkItem> bookmarks)
    {
        var copy = (AppSettingsData)MemberwiseClone();
        copy.Bookmarks = bookmarks;
        copy.WebDarkExcludedHosts = WebDarkExcludedHosts != null ? [.. WebDarkExcludedHosts] : [];
        copy.WebDarkForcedHosts = WebDarkForcedHosts != null ? [.. WebDarkForcedHosts] : [];
        return copy;
    }

    // Cleaner Preferences
    public bool AutoCheckThumbcacheOnStartup { get; set; }
    public bool AutoFlushDnsOnExit { get; set; }
    public bool AutoWipeJumpList { get; set; } = true;

    // Camouflage
    public int CamouflageIndex { get; set; } = 0;

    // App Updates
    public bool AutoCheckUpdates { get; set; } = true;

    // Vault Image Slideshow
    public double VaultSlideshowIntervalSeconds { get; set; } = 4.0; // 1..120
    public bool VaultSlideshowLoop { get; set; } = true;
    public bool VaultSlideshowShuffle { get; set; } = false;
    public bool VaultSlideshowShowProgress { get; set; } = true;

    // Web Force Dark Mode
    public string WebDarkMode { get; set; } = "FollowAppDark"; // Off, FollowAppDark, Always
    public string WebDarkStyle { get; set; } = "Smart"; // Smart, Warm
    public int WebDarkBrightness { get; set; } = 96; // 70..115
    public int WebDarkContrast { get; set; } = 100; // 80..125
    public int WebDarkWarmth { get; set; } = 0; // 0..40
    public List<string> WebDarkExcludedHosts { get; set; } = [];
    public List<string> WebDarkForcedHosts { get; set; } = [];

    // Immersive Reader Mode
    public string ReaderTheme { get; set; } = "Auto"; // Auto, Dark, Light, Sepia, Dim
    public string ReaderFontFamily { get; set; } = "Sans"; // Sans, Serif, Mono
    public int ReaderFontSize { get; set; } = 18; // 14..28
    public double ReaderLineHeight { get; set; } = 1.8; // 1.55..2.15
    public int ReaderMaxWidth { get; set; } = 760; // 600..960
}

/// <summary>
/// Settings persistence. Writes are atomic (temp file + replace) and a .bak copy of the
/// last known good file is kept, so a crash while saving can never silently reset the
/// user's configuration.
/// </summary>
public partial class SettingsService
{
    private static readonly Lazy<SettingsService> Shared = new(() => new SettingsService());
    public static SettingsService Instance => Shared.Value;

    private readonly string _settingsFilePath;
    private readonly string _settingsBackupPath;
    private readonly object _saveGate = new();
    private readonly object _workspaceGate = new();
    // Transfer a warmed index between immutable snapshots under this short
    // cache lock. Readers never take the DPAPI write lock to look up a star.
    private readonly object _bookmarkIndexGate = new();
    private readonly record struct IndexedBookmark(BookmarkItem First, bool Multiple = false);
    private readonly ConditionalWeakTable<ImmutableList<BookmarkItem>, Dictionary<BrowserAddress.PageKey, IndexedBookmark>> _bookmarkIndexes = new();
    internal sealed class BookmarkSession(bool temporary)
    {
        internal bool Temporary { get; } = temporary;
        // Layout preference only, scoped to the unlocked workspace.
        internal bool? RailExpanded { get; set; }
        internal string RailFolderId { get; set; } = string.Empty;
        internal string? DownloadDirectoryName { get; } = temporary ? $"session-{Environment.ProcessId}-{Guid.NewGuid():N}" : null;
        internal volatile ImmutableList<BookmarkItem> Items = [];
        internal volatile ImmutableList<BookmarkFolder> Folders = [];
    }
    // Services opened directly against an isolated settings file work with its
    // persistent data. The application's shared instance starts locked.
    private volatile BookmarkSession? _bookmarkSession;
    private readonly VaultService _vault;
    private readonly string? _legacySettingsFile;
    private string? _legacyProtectedPath;
    private bool _pendingLegacy;
    private bool _checkedPreferencesBackup;
    private static readonly byte[] Entropy = "StealthWorkspace.Preferences.v2"u8.ToArray();
    private static readonly JsonSerializerOptions Preferences = PreferenceOptions();
    private AppSettingsData? _savedPreferences;
    private byte[]? _lastPreferences;
    private readonly object _preferenceQueue = new();
    private CancellationTokenSource? _delay;
    private Task<bool> _pendingWrite = Task.FromResult(true);

    private static JsonSerializerOptions PreferenceOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(type =>
        {
            if (type.Type != typeof(AppSettingsData)) return;
            foreach (var field in type.Properties.Where(p => p.Name is "Bookmarks" or "BookmarkFolders").ToArray())
                type.Properties.Remove(field);
        });
        return new() { TypeInfoResolver = resolver };
    }
    internal BookmarkSession? ActiveBookmarkSession => _bookmarkSession;
    internal BookmarkSession? PersonalBookmarkSession => _bookmarkSession is { Temporary: false } current ? current : null;
    internal ImmutableList<BookmarkItem> CurrentBookmarks => BookmarksFor(_bookmarkSession);

    private ImmutableList<BookmarkItem> BookmarksFor(BookmarkSession? session) => session == null
        ? [] : session.Temporary ? session.Items : Data.Bookmarks;

    internal void SetBookmarkWorkspace(bool? decoy)
    {
        BookmarkSession? session;
        // Locking must revoke the library immediately, including while a worker is
        // importing many rows or flushing a large encrypted catalog.
        lock (_workspaceGate)
        {
            // A completed personal unlock may reach this worker after a lock or
            // a newer temporary unlock. Leave that newer workspace intact.
            if (decoy == false && (!_vault.IsUnlocked || _vault.IsDecoyMode)) return;
            if (_bookmarkSession?.Temporary == decoy) return;
            if (_bookmarkSession is { } previous) { previous.Items = []; previous.Folders = []; }
            Data.Bookmarks = []; Data.BookmarkFolders = [];
            _bookmarkIndexes.Clear();
            if (_savedPreferences != null) { Data = _savedPreferences; _savedPreferences = null; }
            session = _bookmarkSession = decoy.HasValue ? new(decoy.Value) : null;
            if (decoy == true)
            {
                _savedPreferences = Data;
                Data = Data.WithBookmarks([]);
                // Site rules identify previously visited hosts in the personal space.
                Data.WebDarkForcedHosts = [];
                Data.WebDarkExcludedHosts = [];
            }
            if (decoy != false) return;
        }
        lock (_saveGate)
            if (ReferenceEquals(session, _bookmarkSession)) LoadPrivateLibrary(session!);
    }

    internal void ReloadPrivateBookmarksFromVault()
    {
        BookmarkSession? session;
        lock (_workspaceGate)
        {
            session = _bookmarkSession;
            if (session == null || session.Temporary || !_vault.IsUnlocked || _vault.IsDecoyMode) return;
        }
        lock (_saveGate)
        {
            if (ReferenceEquals(session, _bookmarkSession))
            {
                LoadPrivateLibrary(session);
            }
        }
        NotifySettingsChanged();
    }

    public AppSettingsData Data { get; private set; }

    /// <summary>True when the persisted settings file existed but could not be read.</summary>
    public bool LoadFailed { get; private set; }
    public bool ReadDeferred { get; private set; }

    private enum SettingsReadState { Valid, Missing, Invalid, Unavailable }

    public event Action? SettingsChanged;

    public SettingsService() : this(AppPaths.EnsureDataRoot(),
        AppPaths.HasDataRootOverride || AppPaths.IsSecondary ? null : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "StealthVault_Store", "settings.json"), VaultService.Instance)
    {
    }

    // Explicit paths keep migration fault tests away from the real user data and
    // installed application's legacy directory. Production uses the constructor above.
    internal SettingsService(string dataRoot, string? legacySettingsFile, VaultService? vault = null)
    {
        _vault = vault ?? new VaultService(dataRoot);
        _legacySettingsFile = legacySettingsFile;
        _settingsFilePath = Path.Combine(Path.GetFullPath(dataRoot), "settings.dat");
        _settingsBackupPath = _settingsFilePath + ".bak";
        try { Directory.CreateDirectory(Path.GetDirectoryName(_settingsFilePath)!); }
        catch { /* Reads/default settings still work if persistence is unavailable. */ }

        Data = LoadSettings();
        if (!LoadFailed && !File.Exists(_settingsFilePath) && !File.Exists(_settingsBackupPath) && File.Exists(_legacySettingsFile))
        {
            _pendingLegacy = true;
            if (!ReadDeferred)
            {
                try { using var input = File.OpenRead(_legacySettingsFile!); Data = JsonSerializer.Deserialize<AppSettingsData>(input, Preferences) ?? Data; }
                catch (Exception ex) { AppLog.Warn("旧偏好设置暂不可读取", ex); }
            }
        }
        Normalize();
        if (!LoadFailed && !Data.BrowserFirstExperience)
        {
            Data.DefaultStartPage = "browser";
            Data.BrowserFirstExperience = true;
            if (!_pendingLegacy) SaveSettings();
        }
    }

    private void LoadPrivateLibrary(BookmarkSession session)
    {
        bool Publish((ImmutableList<BookmarkItem> Items, ImmutableList<BookmarkFolder> Folders, bool Migrated) library)
        {
            lock (_workspaceGate)
            {
                if (!ReferenceEquals(session, _bookmarkSession)) return false;
                Data.Bookmarks = library.Items;
                Data.BookmarkFolders = library.Folders;
                return true;
            }
        }
        try
        {
            var stored = _vault.PrivateBookmarks();
            if (!Publish(stored) || ReadDeferred || LoadFailed) return;
            if (!_pendingLegacy && !_checkedPreferencesBackup && _lastPreferences != null && File.Exists(_settingsBackupPath))
            {
                // An older fallback can survive restoration of a newer primary preference file.
                // Inspect it only inside the personal workspace.
                _ = TryLoadFrom(_settingsBackupPath, out var state);
                _checkedPreferencesBackup = state != SettingsReadState.Unavailable;
            }
            if (_pendingLegacy)
            {
                AppSettingsData? legacy = null;
                bool import = !stored.Migrated && stored.Items.IsEmpty && stored.Folders.IsEmpty;
                if (import && _legacyProtectedPath is { } encrypted)
                {
                    byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(encrypted), null, DataProtectionScope.CurrentUser);
                    try { legacy = JsonSerializer.Deserialize<AppSettingsData>(plain); }
                    finally { CryptographicOperations.ZeroMemory(plain); }
                }
                else if (import) { using var input = File.OpenRead(_legacySettingsFile!); legacy = JsonSerializer.Deserialize<AppSettingsData>(input); }
                if (import && legacy == null) return;
                if (legacy != null) Normalize(legacy);
                if (!_vault.SavePrivateBookmarks(legacy?.Bookmarks ?? stored.Items, legacy?.BookmarkFolders ?? stored.Folders,
                    () => ReferenceEquals(session, _bookmarkSession), migrate: true)) return;
                stored = _vault.PrivateBookmarks();
                if (!Publish(stored)) return;
                // Commit the encrypted library first. Either legacy generation
                // may still contain private entries after an interrupted upgrade.
                byte[] preferences = JsonSerializer.SerializeToUtf8Bytes(Data, Preferences);
                if (!WritePreferences(preferences, replaceLegacy: true)) return;
                _pendingLegacy = false;
                _legacyProtectedPath = null;
            }
            // A valid current generation wins over an obsolete legacy copy.
            if (_legacySettingsFile != null && File.Exists(_legacySettingsFile) && File.Exists(_settingsFilePath))
            {
                using (var check = File.OpenRead(_legacySettingsFile))
                    if (JsonSerializer.Deserialize<AppSettingsData>(check, Preferences) == null) return;
                CryptoService.ShredWorkspaceFile(_legacySettingsFile, 1);
            }
        }
        catch (Exception ex) { AppLog.Warn("收藏升级尚未完成，原文件已保留", ex); }
    }

    public AppSettingsData LoadSettings()
    {
        var loaded = TryLoadFrom(_settingsFilePath, out var primary);
        ReadDeferred = primary == SettingsReadState.Unavailable;
        LoadFailed = primary is SettingsReadState.Invalid or SettingsReadState.Unavailable;
        if (loaded != null) return loaded;

        if (primary == SettingsReadState.Invalid)
        {
            AppLog.Error("设置文件无法解密/解析，尝试备份", null);
            if (!BackupCorruptFile(_settingsFilePath)) ReadDeferred = true;
        }

        loaded = TryLoadFrom(_settingsBackupPath, out var fallback);
        ReadDeferred |= fallback == SettingsReadState.Unavailable;
        if (loaded != null)
        {
            AppLog.Warn(ReadDeferred ? "主设置暂不可访问，使用只读备份" : "已从设置备份恢复");
            LoadFailed = ReadDeferred;
            return loaded;
        }

        LoadFailed |= fallback != SettingsReadState.Missing;
        // Defaults already open the browser. A new workspace can use them in memory
        // until a preference changes; older saved settings still run their migration.
        return new AppSettingsData { BrowserFirstExperience = primary == SettingsReadState.Missing && fallback == SettingsReadState.Missing };
    }

    private AppSettingsData? TryLoadFrom(string path, out SettingsReadState state)
    {
        state = SettingsReadState.Invalid;
        try
        {
            byte[] encrypted = File.ReadAllBytes(path);
            if (encrypted.Length == 0) return null;
            byte[] decrypted;
            bool legacy = false;
            try { decrypted = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser); }
            catch (CryptographicException)
            {
                decrypted = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                legacy = true;
            }
            try
            {
                var settings = JsonSerializer.Deserialize<AppSettingsData>(decrypted, Preferences);
                if (settings != null && legacy) { _legacyProtectedPath = path; _pendingLegacy = true; }
                if (settings != null && !legacy && path == _settingsFilePath) _lastPreferences = JsonSerializer.SerializeToUtf8Bytes(settings, Preferences);
                if (settings != null) state = SettingsReadState.Valid;
                return settings;
            }
            finally { CryptographicOperations.ZeroMemory(decrypted); }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            state = SettingsReadState.Missing;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            if (ex is IOException or UnauthorizedAccessException) state = SettingsReadState.Unavailable;
            AppLog.Warn($"读取设置失败: {ex.GetType().Name}");
            return null;
        }
    }

    public bool SaveSettings() => SaveSettings(null);

    private bool SaveSettings(ImmutableList<BookmarkItem>? bookmarkChange, Action? transferIndex = null, ImmutableList<BookmarkFolder>? folderChange = null, BookmarkSession? expected = null)
    {
        lock (_saveGate)
        {
            if (ReadDeferred || (expected != null && !ReferenceEquals(expected, _bookmarkSession))) return false;
            if (_bookmarkSession?.Temporary == true) { NotifySettingsChanged(); return true; }
            if (_pendingLegacy) return false;
            if (bookmarkChange != null)
            {
                var session = expected;
                var folders = folderChange ?? Data.BookmarkFolders;
                if (session == null || !_vault.SavePrivateBookmarks(bookmarkChange, folders, () => ReferenceEquals(session, _bookmarkSession))) return false;
                lock (_workspaceGate)
                {
                    if (!ReferenceEquals(session, _bookmarkSession)) return false;
                    transferIndex?.Invoke();
                    Data.Bookmarks = bookmarkChange;
                    Data.BookmarkFolders = folders;
                }
            }
            else
            {
                var copy = Data.WithBookmarks([]);
                copy.BookmarkFolders = [];
                Normalize(copy);
                if (!WritePreferences(JsonSerializer.SerializeToUtf8Bytes(copy, Preferences))) return false;
            }
            NotifySettingsChanged();
            return true;
        }
    }

    // The short UI snapshot excludes the library. Newer requests cancel only the
    // debounce delay; writes already in progress finish in order before the next.
    internal Task<bool> QueuePreferences()
    {
        AppSettingsData? snapshot = null;
        lock (_workspaceGate)
        {
            if (_bookmarkSession?.Temporary != true)
            {
                if (ReadDeferred || _pendingLegacy) return Task.FromResult(false);
                snapshot = Data.WithBookmarks([]);
                snapshot.BookmarkFolders = [];
            }
        }
        NotifySettingsChanged();
        if (snapshot == null) return Task.FromResult(true);
        lock (_preferenceQueue)
        {
            _delay?.Cancel();
            var delay = _delay = new CancellationTokenSource();
            var prior = _pendingWrite;
            return _pendingWrite = Task.Run(async () =>
            {
                try
                {
                    await prior.ConfigureAwait(false);
                    await Task.Delay(150, delay.Token).ConfigureAwait(false);
                    Normalize(snapshot);
                    byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, Preferences);
                    lock (_saveGate) return WritePreferences(bytes);
                }
                catch (OperationCanceledException) { return true; }
                finally
                {
                    lock (_preferenceQueue) { if (_delay == delay) _delay = null; delay.Dispose(); }
                }
            });
        }
    }

    internal Task<bool> FlushPreferences() { lock (_preferenceQueue) return _pendingWrite; }

    private bool WritePreferences(byte[] bytes, bool replaceLegacy = false)
    {
        try
        {
            if (!replaceLegacy && _lastPreferences != null && bytes.AsSpan().SequenceEqual(_lastPreferences)) return true;
            byte[] encrypted = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
            string temp = _settingsFilePath + ".tmp";
            if (replaceLegacy && File.Exists(_settingsBackupPath))
            {
                File.WriteAllBytes(temp, encrypted);
                File.Move(temp, _settingsBackupPath, true);
            }
            File.WriteAllBytes(temp, encrypted);
            if (!replaceLegacy && File.Exists(_settingsFilePath))
                File.Replace(temp, _settingsFilePath, _settingsBackupPath, true);
            else File.Move(temp, _settingsFilePath, true);
            _lastPreferences = bytes;
            return true;
        }
        catch (Exception ex) { AppLog.Error("保存偏好设置失败", ex); return false; }
    }

    private static bool BackupCorruptFile(string path)
    {
        try
        {
            string backup = Path.Combine(Path.GetDirectoryName(path)!, $"settings.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.dat");
            File.Move(path, backup);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Clamps/validates every field so a corrupted or hand-edited file cannot cause
    /// out-of-range indexing, integer overflow or unexpected behaviour downstream.</summary>
    public void Normalize() => Normalize(Data);

    private static void Normalize(AppSettingsData d)
    {
        d.Bookmarks ??= [];
        d.BookmarkFolders ??= [];
        if (d.Bookmarks.Any(b => b == null || string.IsNullOrWhiteSpace(b.Url)))
            d.Bookmarks = d.Bookmarks.RemoveAll(b => b == null || string.IsNullOrWhiteSpace(b.Url));
        foreach (var b in d.Bookmarks)
        {
            b.Title ??= string.Empty;
        }

        d.AppTheme = d.AppTheme switch
        {
            "Dark" => "Dark",
            "Light" => "Light",
            _ => "Default"
        };

        d.DefaultStartPage = d.DefaultStartPage switch
        {
            "vault" or "browser" or "cleaner" or "player" => d.DefaultStartPage,
            _ => "browser"
        };

        d.SearchEngine = d.SearchEngine switch
        {
            "DuckDuckGo" or "Startpage" or "Bing" or "Google" => d.SearchEngine,
            _ => "DuckDuckGo"
        };

        d.AutoLockMinutes = d.AutoLockMinutes switch
        {
            0 or 5 or 15 or 30 => d.AutoLockMinutes,
            _ => 5
        };

        d.ShredPasses = d.ShredPasses switch
        {
            1 or 3 or 7 => d.ShredPasses,
            _ => 3
        };

        d.BossKeyAction = d.BossKeyAction == 2 ? 2 : 0;
        d.CamouflageIndex = Math.Clamp(d.CamouflageIndex, 0, 3);

        // Normalize Vault Slideshow, Force Dark Mode & Reader Mode settings
        if (!double.IsFinite(d.VaultSlideshowIntervalSeconds)) d.VaultSlideshowIntervalSeconds = 4.0;
        d.VaultSlideshowIntervalSeconds = Math.Clamp(Math.Round(d.VaultSlideshowIntervalSeconds, 1), 1.0, 120.0);

        d.WebDarkMode = d.WebDarkMode switch
        {
            "Off" or "FollowAppDark" or "Always" => d.WebDarkMode,
            _ => "FollowAppDark"
        };
        d.WebDarkStyle = d.WebDarkStyle switch
        {
            "Smart" or "Warm" => d.WebDarkStyle,
            _ => "Smart"
        };
        d.WebDarkBrightness = Math.Clamp(d.WebDarkBrightness, 70, 115);
        d.WebDarkContrast = Math.Clamp(d.WebDarkContrast, 80, 125);
        d.WebDarkWarmth = Math.Clamp(d.WebDarkWarmth, 0, 40);
        d.WebDarkExcludedHosts = NormalizeHostList(d.WebDarkExcludedHosts);
        d.WebDarkForcedHosts = NormalizeHostList(d.WebDarkForcedHosts);

        d.ReaderTheme = d.ReaderTheme switch
        {
            "Auto" or "Dark" or "Light" or "Sepia" or "Dim" => d.ReaderTheme,
            _ => "Auto"
        };
        d.ReaderFontFamily = d.ReaderFontFamily switch
        {
            "Sans" or "Serif" or "Mono" => d.ReaderFontFamily,
            _ => "Sans"
        };
        d.ReaderFontSize = Math.Clamp(d.ReaderFontSize, 14, 28);
        d.ReaderLineHeight = Math.Clamp(d.ReaderLineHeight, 1.4, 2.2);
        d.ReaderMaxWidth = Math.Clamp(d.ReaderMaxWidth, 580, 980);
    }

    private static List<string> NormalizeHostList(List<string>? hosts)
    {
        if (hosts == null || hosts.Count == 0) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clean = new List<string>(hosts.Count);
        foreach (string h in hosts)
        {
            string? norm = BrowserDarkMode.WebDarkModeService.NormalizeHost(h);
            if (norm != null && seen.Add(norm)) clean.Add(norm);
        }
        return clean;
    }

    private void NotifySettingsChanged()
    {
        if (SettingsChanged is not { } changed) return;
        foreach (Action subscriber in changed.GetInvocationList())
            try { subscriber(); }
            catch (Exception ex) { AppLog.Warn("刷新设置视图失败: " + ex.GetType().Name); }
    }

    public bool IsBookmarked(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var bookmarks = CurrentBookmarks;
        if (bookmarks.Count >= 32)
            return FindIndexedBookmark(bookmarks, BrowserAddress.PageKey.From(url), out _);
        return bookmarks.Any(b => BrowserAddress.SamePage(b.Url, url));
    }

    internal BookmarkItem? FirstBookmark(ImmutableList<BookmarkItem> bookmarks, Uri address, string? preferredFolder = null)
    {
        if (bookmarks.Count >= 32)
        {
            if (!FindIndexedBookmark(bookmarks, BrowserAddress.PageKey.From(address), out var match)) return null;
            if (!match.Multiple || preferredFolder == null || match.First?.FolderId == preferredFolder) return match.First;
            return bookmarks.Find(item => item.FolderId == preferredFolder && BrowserAddress.SamePage(address, item.Url)) ?? match.First;
        }
        BookmarkItem? first = null;
        foreach (var item in bookmarks)
        {
            if (!BrowserAddress.SamePage(address, item.Url)) continue;
            if (preferredFolder == null || item.FolderId == preferredFolder) return item;
            first ??= item;
        }
        return first;
    }

    private bool FindIndexedBookmark(ImmutableList<BookmarkItem> bookmarks, BrowserAddress.PageKey key, out IndexedBookmark match)
    {
        lock (_bookmarkIndexGate)
        {
            var index = _bookmarkIndexes.GetValue(bookmarks, static items =>
            {
                var result = new Dictionary<BrowserAddress.PageKey, IndexedBookmark>(items.Count);
                foreach (var item in items)
                {
                    var address = BrowserAddress.PageKey.From(item.Url);
                    if (!result.TryAdd(address, new(item)) && !result[address].Multiple)
                        result[address] = result[address] with { Multiple = true };
                }
                return result;
            });
            return index.TryGetValue(key, out match);
        }
    }

    private static BookmarkItem NewBookmark(string? title, Uri uri, DateTime created, string folderId = "", int? position = null, string? syncId = null)
    {
        string name = string.IsNullOrWhiteSpace(title) ? uri.Host : title.Trim();
        if (name.Length > 200) name = name[..(char.IsHighSurrogate(name[199]) ? 199 : 200)];
        return new BookmarkItem { SyncId = syncId ?? Guid.NewGuid().ToString("N"), Title = name, Url = uri.AbsoluteUri, CreatedAt = created, FolderId = folderId, Position = position };
    }

    public bool AddBookmark(string title, string url) => AddBookmark(title, url, _bookmarkSession);

    internal bool AddBookmark(string title, string url, BookmarkSession? session)
    {
        if (session == null) return false;
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0) return false;
        lock (_saveGate)
        {
            if (!ReferenceEquals(_bookmarkSession, session)) return false;
            var bookmarks = BookmarksFor(session);
            var key = BrowserAddress.PageKey.From(uri);
            if (bookmarks.Count >= 32 ? FindIndexedBookmark(bookmarks, key, out _) : bookmarks.Any(b => BrowserAddress.SamePage(uri, b.Url))) return true;
            var item = NewBookmark(title, uri, DateTime.Now);
            return SaveBookmarks(session, bookmarks.Insert(0, item), index => index[key] = new(item));
        }
    }

    public bool RemoveBookmark(string url) => RemoveBookmark(url, _bookmarkSession);

    internal bool RemoveBookmark(string url, BookmarkSession? session)
    {
        if (session == null) return false;
        if (string.IsNullOrWhiteSpace(url)) return false;
        lock (_saveGate)
        {
            if (!ReferenceEquals(_bookmarkSession, session)) return false;
            var bookmarks = BookmarksFor(session);
            var key = BrowserAddress.PageKey.From(url);
            IndexedBookmark match = default;
            if (bookmarks.Count >= 32 && !FindIndexedBookmark(bookmarks, key, out match)) return true;
            var updated = match is { First: not null, Multiple: false } ? bookmarks.Remove(match.First) : bookmarks.RemoveAll(b => BrowserAddress.SamePage(b.Url, url));
            return updated.Count == bookmarks.Count || SaveBookmarks(session, updated, index => index.Remove(key));
        }
    }

    public bool RenameBookmark(string url, string title) => RenameBookmark(url, title, _bookmarkSession);

    internal bool RenameBookmark(string url, string title, BookmarkSession? session)
    {
        if (session == null) return false;
        title = title.Trim();
        if (title.Length == 0) return false;
        lock (_saveGate)
        {
            if (!ReferenceEquals(_bookmarkSession, session)) return false;
            var bookmarks = BookmarksFor(session);
            var key = BrowserAddress.PageKey.From(url);
            IndexedBookmark match = default;
            if (bookmarks.Count >= 32 && !FindIndexedBookmark(bookmarks, key, out match)) return false;
            var item = match.First ?? bookmarks.FirstOrDefault(b => BrowserAddress.SamePage(b.Url, url));
            if (item == null) return false;
            if (item.Title == title) return true;
            if (title.Length > 200) title = title[..(char.IsHighSurrogate(title[199]) ? 199 : 200)];
            var replacement = new BookmarkItem { SyncId = item.StableId, Title = title, Url = item.Url, CreatedAt = item.CreatedAt, FolderId = item.FolderId, Position = item.Position };
            return SaveBookmarks(session, bookmarks.Replace(item, replacement), index => index[key] = new(replacement, match.Multiple));
        }
    }

    internal bool ImportBookmarks(IReadOnlyList<BookmarkItem> incoming, out int added, CancellationToken token = default, BookmarkSession? expectedSession = null)
    {
        added = 0;
        var session = expectedSession ?? PersonalBookmarkSession;
        if (session == null || session.Temporary) return false;
        token.ThrowIfCancellationRequested();
        lock (_saveGate)
        {
            if (!ReferenceEquals(session, _bookmarkSession)) return false;
            var bookmarks = BookmarksFor(session);
            var newKeys = new Dictionary<BrowserAddress.PageKey, BookmarkItem>();
            var additions = new List<BookmarkItem>();
            foreach (var item in incoming)
            {
                token.ThrowIfCancellationRequested();
                if (!Uri.TryCreate(item.Url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                    uri.UserInfo.Length != 0) continue;
                var key = BrowserAddress.PageKey.From(uri);
                if (newKeys.ContainsKey(key) || FindIndexedBookmark(bookmarks, key, out _)) continue;
                var fresh = NewBookmark(item.Title, uri, item.CreatedAt);
                newKeys.Add(key, fresh);
                additions.Add(fresh);
            }
            token.ThrowIfCancellationRequested();
            if (additions.Count == 0) return true;
            if (!SaveBookmarks(session, bookmarks.InsertRange(0, additions), index =>
                { foreach (var pair in newKeys) index[pair.Key] = new(pair.Value); })) return false;
            added = additions.Count;
            return true;
        }
    }

    // The caller holds _saveGate from the initial snapshot through persistence.
    private bool SaveBookmarks(BookmarkSession session, ImmutableList<BookmarkItem> updated, Action<Dictionary<BrowserAddress.PageKey, IndexedBookmark>> updateIndex)
    {
        if (!ReferenceEquals(session, _bookmarkSession)) return false;
        var previous = BookmarksFor(session);
        void TransferIndex()
        {
            lock (_bookmarkIndexGate)
            {
                if (updated.Count >= 32 && _bookmarkIndexes.TryGetValue(previous, out var index))
                {
                    _bookmarkIndexes.Remove(previous);
                    updateIndex(index);
                    _bookmarkIndexes.AddOrUpdate(updated, index);
                }
            }
        }
        if (session.Temporary)
        {
            lock (_workspaceGate)
            {
                if (!ReferenceEquals(session, _bookmarkSession)) return false;
                TransferIndex();
                session.Items = updated;
            }
            NotifySettingsChanged();
            return true;
        }
        return SaveSettings(updated, TransferIndex, expected: session);
    }

    public string GetSearchUrl(string query)
    {
        string encoded = Uri.EscapeDataString(query ?? string.Empty);
        return Data.SearchEngine switch
        {
            "Startpage" => $"https://www.startpage.com/do/search?q={encoded}",
            "Bing" => $"https://www.bing.com/search?q={encoded}",
            "Google" => $"https://www.google.com/search?q={encoded}",
            _ => $"https://duckduckgo.com/?q={encoded}"
        };
    }

    public string GetSearchHomeUrl()
    {
        return Data.SearchEngine switch
        {
            "Startpage" => "https://www.startpage.com",
            "Bing" => "https://www.bing.com",
            "Google" => "https://www.google.com",
            _ => "https://duckduckgo.com"
        };
    }
}
