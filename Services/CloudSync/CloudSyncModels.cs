using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace StealthWorkspace.Services.CloudSync;

public enum CloudSyncMode
{
    SmartMerge = 0,
    ForceUpload = 1,
    ForceDownload = 2
}

public sealed class CloudSyncConfig : IJsonOnDeserializing
{
    public const string DefaultServerUrl = "https://sync.stealthworkspace.win";
    public const string LegacyServerUrl = "https://stealth-cloud-sync.stealth-sync-liu.workers.dev";
    internal const string AccountCenterUrl = "https://id.stealthworkspace.win/";
    internal const string AdminCenterUrl = "https://admin.stealthworkspace.win/";
    internal static bool IsLegacyService(string? url) =>
        string.Equals(url?.Trim().TrimEnd('/'),LegacyServerUrl,StringComparison.OrdinalIgnoreCase);
    internal static bool IsOfficialService(string? url) => url?.Trim().TrimEnd('/').ToLowerInvariant() is
        DefaultServerUrl or "https://id.stealthworkspace.win" or "https://stealth-cloud-sync.canonliuliang-cloud.workers.dev";

    public string ServerUrl { get; set; } = DefaultServerUrl;
    // A token from an incomplete saved profile must never be sent to a newly chosen default.
    void IJsonOnDeserializing.OnDeserializing() => ServerUrl = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public DateTime? TokenExpiresUtc { get; set; }

    // Existing V1 profiles already opted in. New email-only sessions explicitly start disconnected.
    public int Protocol { get; set; } = 1;
    public bool SyncEnabled { get; set; } = true;
    public bool VaultBound { get; set; } = true;
    public bool NeedsMigration { get; set; }
    public string VaultSalt { get; set; } = "";
    public int VaultIterations { get; set; }
    public bool PasswordPending { get; set; }
    public string Storage { get; set; } = "";
    public long MaxBlobBytes { get; set; }
    public long RemoteRevision { get; set; }
    public bool AutoSync { get; set; } = true;
    public bool SyncBookmarks { get; set; } = true;
    public bool SyncMediaVault { get; set; } = true;
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string DeviceName { get; set; } = Environment.MachineName;

    [JsonIgnore]
    public bool IsSignedIn =>
        !string.IsNullOrWhiteSpace(ServerUrl) &&
        !string.IsNullOrWhiteSpace(Email) &&
        !string.IsNullOrWhiteSpace(AccessToken);

    [JsonIgnore]
    public string EffectiveServerUrl =>
        string.IsNullOrWhiteSpace(ServerUrl) ? DefaultServerUrl : ServerUrl.Trim().TrimEnd('/');

    internal CloudAccountDisplay Display() => new(IsSignedIn, Email, EffectiveServerUrl, DeviceName, AutoSync,
        SyncMediaVault, SyncEnabled, Protocol, VaultBound, Storage, MaxBlobBytes, RemoteRevision, PasswordPending, SyncBookmarks);
}

public sealed record CloudAccountDisplay(bool IsSignedIn, string Email, string EffectiveServerUrl, string DeviceName, bool AutoSync,
    bool IncludeMedia = true, bool SyncEnabled = false, int Protocol = 0, bool VaultBound = false,
    string Storage = "", long MaxBlobBytes = 0, long RemoteRevision = 0, bool PasswordPending = false, bool IncludeBookmarks = true)
{
    // Only a NEW mailbox challenge may move to the new service. Existing
    // credentials, sync jobs and private servers keep their original origin.
    internal bool UsesPreviousService => Protocol != 2 && CloudSyncConfig.IsLegacyService(EffectiveServerUrl);
    internal string SignInServer => UsesPreviousService ? CloudSyncConfig.DefaultServerUrl : EffectiveServerUrl;
}

public sealed record AccountEvent(string Device, string Kind, long HappenedAt);
internal sealed record EmailChallenge(string ChallengeId, int ResendSeconds, int ExpiresSeconds);
internal sealed record SignInChallenge(string Email, string Server, EmailChallenge Challenge, CloudHealthResult Health);
internal sealed record VerifiedMailbox(string UserId, string Email, string SessionId, string AccessToken, DateTime ExpiresAtUtc,
    bool NeedsMigration, bool Bound, long Revision, string KdfSaltHex, int KdfIterations);
internal sealed record VaultAccessResult(bool Ok, string? SessionId, string? AccessToken, DateTime? ExpiresAtUtc);
internal sealed record CloudRotation(string CurrentAuthHashHex, string KdfSaltHex, int KdfIterations, string AuthHashHex);
internal sealed record SyncEstimate(int Bookmarks, int Groups, int Media, long Bytes, int TooLarge);

public sealed class CloudSyncHistoryEntry
{
    public DateTime TimestampUtc { get; set; }
    public string Direction { get; set; } = string.Empty;
    public bool Succeeded { get; set; } = true;
    public long Revision { get; set; }
    public int UploadedBlobs { get; set; }
    public int DownloadedBlobs { get; set; }
    public int DeletedRemoteBlobs { get; set; }
    public long UploadedBytes { get; set; }
    public long DownloadedBytes { get; set; }
    public int TotalBookmarks { get; set; }
    public int TotalMediaItems { get; set; }
    public string Summary { get; set; } = string.Empty;

    public CloudSyncHistoryEntry Clone() => new()
    {
        TimestampUtc = TimestampUtc,
        Direction = Direction,
        Succeeded = Succeeded,
        Revision = Revision,
        UploadedBlobs = UploadedBlobs,
        DownloadedBlobs = DownloadedBlobs,
        DeletedRemoteBlobs = DeletedRemoteBlobs,
        UploadedBytes = UploadedBytes,
        DownloadedBytes = DownloadedBytes,
        TotalBookmarks = TotalBookmarks,
        TotalMediaItems = TotalMediaItems,
        Summary = Summary
    };
}

public sealed class CloudSyncState
{
    public const int MaxHistoryEntries = 20;

    public long LastSyncedRevision { get; set; }
    public string LastSyncedCatalogSha256 { get; set; } = string.Empty;
    public DateTime? LastSyncedUtc { get; set; }
    public string RemoteVaultIdentity { get; set; } = string.Empty;
    public string LastSummary { get; set; } = string.Empty;
    public string LastError { get; set; } = string.Empty;
    public bool SessionRevoked { get; set; }
    public bool ScopeChanged { get; set; }
    public bool Conflict { get; set; }
    public bool RemoteMedia { get; set; }
    public bool RemoteBookmarks { get; set; }
    public int LastKnownBookmarkCount { get; set; }
    public int LastKnownMediaCount { get; set; }
    public List<CloudSyncHistoryEntry> History { get; set; } = [];

    public void AddHistory(CloudSyncHistoryEntry entry)
    {
        History ??= [];
        // Coalesce consecutive identical no-op checks so automatic background polls don't crowd out real transfers.
        if (entry.Succeeded &&
            string.Equals(entry.Direction, "noop", StringComparison.OrdinalIgnoreCase) &&
            History.Count > 0 &&
            History[0].Succeeded &&
            string.Equals(History[0].Direction, "noop", StringComparison.OrdinalIgnoreCase) &&
            History[0].Revision == entry.Revision)
        {
            History[0] = entry;
            return;
        }

        History.Insert(0, entry);
        if (History.Count > MaxHistoryEntries)
            History.RemoveRange(MaxHistoryEntries, History.Count - MaxHistoryEntries);
    }

    public CloudSyncState Clone()
    {
        var copy = new CloudSyncState
        {
            LastSyncedRevision = LastSyncedRevision,
            LastSyncedCatalogSha256 = LastSyncedCatalogSha256,
            LastSyncedUtc = LastSyncedUtc,
            RemoteVaultIdentity = RemoteVaultIdentity,
            LastSummary = LastSummary,
            LastError = LastError,
            SessionRevoked = SessionRevoked,
            ScopeChanged = ScopeChanged,
            Conflict = Conflict,
            RemoteMedia = RemoteMedia,
            RemoteBookmarks = RemoteBookmarks,
            LastKnownBookmarkCount = LastKnownBookmarkCount,
            LastKnownMediaCount = LastKnownMediaCount,
            History = new List<CloudSyncHistoryEntry>(History?.Count ?? 0)
        };
        if (History != null)
        {
            foreach (var item in History)
                copy.History.Add(item.Clone());
        }
        return copy;
    }
}

public sealed record CloudSyncStorageUsage(
    long TotalBytes,
    int ObjectCount,
    int BlobCount,
    long BlobBytes,
    long MetaBytes,
    DateTime? LastUpdatedAtUtc,
    long? LimitBytes = null);

public sealed record CloudSyncDeviceSession(
    string SessionId,
    string DeviceId,
    string DeviceName,
    string AppVersion,
    DateTime? CreatedAtUtc,
    DateTime? LastSeenAtUtc,
    DateTime? ExpiresAtUtc,
    bool IsCurrent);

public sealed record CloudSyncOverview(
    string UserId,
    string Email,
    long Revision,
    string Storage,
    long MaxBlobBytes,
    CloudSyncStorageUsage Usage,
    List<CloudSyncDeviceSession> Devices, List<AccountEvent>? Events = null, bool Admin = false);

internal sealed class CloudSyncPersistedProfile
{
    public int SchemaVersion { get; set; } = 3;
    public string LocalVaultIdentity { get; set; } = string.Empty;
    public CloudSyncConfig Config { get; set; } = new();
    public CloudSyncState State { get; set; } = new();
    public SyncBaseline? Baseline { get; set; }
}

public sealed record CloudSyncBlobEntry(string Name, long Length, string Sha256)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Parts { get; set; }
}

public sealed record CloudSyncManifest(
    int SchemaVersion,
    long Revision,
    string VaultIdentity,
    DateTime UpdatedUtc,
    string DeviceId,
    string DeviceName,
    string CatalogSha256,
    long CatalogLength,
    bool IncludesMedia,
    List<CloudSyncBlobEntry> Blobs)
{
    // V1 and earlier snapshots always included the bookmark tree.
    public bool IncludesBookmarks { get; init; } = true;
}

public sealed record CloudSyncProgress(string Message, double Fraction);

public sealed record CloudSyncResult(
    string Direction,
    long Revision,
    int UploadedBlobs,
    int DownloadedBlobs,
    int DeletedRemoteBlobs,
    long UploadedBytes,
    long DownloadedBytes,
    int TotalBookmarks,
    int TotalMediaItems,
    string Summary);
