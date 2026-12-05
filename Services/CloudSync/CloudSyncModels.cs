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
        AccessToken = AccessToken,
        TokenExpiresUtc = TokenExpiresUtc,
        AutoSync = AutoSync,
        SyncMediaVault = SyncMediaVault,
        DeviceId = string.IsNullOrWhiteSpace(DeviceId) ? Guid.NewGuid().ToString("N") : DeviceId,
        DeviceName = string.IsNullOrWhiteSpace(DeviceName) ? Environment.MachineName : DeviceName
    };
}

public sealed class CloudSyncState
{
    public long LastSyncedRevision { get; set; }
    public string LastSyncedCatalogSha256 { get; set; } = string.Empty;
    public DateTime? LastSyncedUtc { get; set; }
    public string RemoteVaultIdentity { get; set; } = string.Empty;
    public string LastSummary { get; set; } = string.Empty;
}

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
