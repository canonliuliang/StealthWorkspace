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

public sealed class CloudSyncConfig
{
    public const string DefaultServerUrl = "https://stealth-cloud-sync.stealth-sync-liu.workers.dev";

    public string ServerUrl { get; set; } = DefaultServerUrl;
    public string Email { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public DateTime? TokenExpiresUtc { get; set; }

    // Sync behavior (default: full automatic bidirectional sync of bookmarks + media vault)
    public bool AutoSync { get; set; } = true;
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

    public CloudSyncConfig Clone() => new()
    {
        ServerUrl = EffectiveServerUrl,
        Email = Email,
        UserId = UserId,
        SessionId = SessionId,
        AccessToken = AccessToken,
        TokenExpiresUtc = TokenExpiresUtc,
        AutoSync = AutoSync,
        SyncMediaVault = SyncMediaVault,
        DeviceId = string.IsNullOrWhiteSpace(DeviceId) ? Guid.NewGuid().ToString("N") : DeviceId,
        DeviceName = string.IsNullOrWhiteSpace(DeviceName) ? Environment.MachineName : DeviceName
    };
}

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
    DateTime? LastUpdatedAtUtc);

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
    List<CloudSyncDeviceSession> Devices);

internal sealed class CloudSyncPersistedProfile
{
    public int SchemaVersion { get; set; } = 2;
    public CloudSyncConfig Config { get; set; } = new();
    public CloudSyncState State { get; set; } = new();
}

public sealed record CloudSyncBlobEntry(string Name, long Length, string Sha256);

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
    List<CloudSyncBlobEntry> Blobs);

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
