using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;

namespace StealthWorkspace.Services.CloudSync;

public enum CloudSyncProvider
{
    S3Compatible = 0,
    WebDav = 1,
    SyncFolder = 2
}

public enum CloudSyncMode
{
    SmartMerge = 0,
    ForceUpload = 1,
    ForceDownload = 2
}

public sealed class CloudSyncConfig
{
    public CloudSyncProvider Provider { get; set; } = CloudSyncProvider.SyncFolder;

    // Local / Cloud-drive sync folder (OneDrive, iCloud, Dropbox, Jianguoyun sync folder, LAN share)
    public string SyncFolderPath { get; set; } = string.Empty;

    // S3 / Cloudflare R2 settings
    public string Endpoint { get; set; } = string.Empty;
    public string Region { get; set; } = "auto";
    public string Bucket { get; set; } = string.Empty;
    public string Prefix { get; set; } = "stealth-vault";
    public string AccessKeyId { get; set; } = string.Empty;
    public string SecretAccessKey { get; set; } = string.Empty;

    // WebDAV settings
    public string WebDavUrl { get; set; } = string.Empty;
    public string WebDavUsername { get; set; } = string.Empty;
    public string WebDavPassword { get; set; } = string.Empty;

    // Zero-knowledge sync encryption passphrase (never leaves this device)
    public string SyncPassword { get; set; } = string.Empty;

    // Sync behavior
    public bool SyncMediaVault { get; set; } = true;
    public bool AutoSyncOnUnlock { get; set; }
    public bool AllowInsecureLocalHttp { get; set; }
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string DeviceName { get; set; } = Environment.MachineName;

    [JsonIgnore]
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(SyncPassword) &&
        SyncPassword.Length >= CloudSyncCrypto.MinimumPasswordLength &&
        Provider switch
        {
            CloudSyncProvider.SyncFolder => !string.IsNullOrWhiteSpace(SyncFolderPath),
            CloudSyncProvider.S3Compatible =>
                !string.IsNullOrWhiteSpace(Endpoint) && !string.IsNullOrWhiteSpace(Bucket) &&
                !string.IsNullOrWhiteSpace(AccessKeyId) && !string.IsNullOrWhiteSpace(SecretAccessKey),
            CloudSyncProvider.WebDav => !string.IsNullOrWhiteSpace(WebDavUrl),
            _ => false
        };

    public static string? DetectRecommendedSyncFolder()
    {
        foreach (string env in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
        {
            string? val = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(val) && Directory.Exists(val))
                return Path.Combine(val, "StealthSync");
        }
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
        {
            foreach (string name in new[] { "OneDrive", "iCloudDrive", "Dropbox" })
            {
                string candidate = Path.Combine(profile, name);
                if (Directory.Exists(candidate))
                    return Path.Combine(candidate, "StealthSync");
            }
        }
        return null;
    }

    public CloudSyncConfig Clone() => new()
    {
        Provider = Provider,
        SyncFolderPath = SyncFolderPath,
        Endpoint = Endpoint,
        Region = Region,
        Bucket = Bucket,
        Prefix = Prefix,
        AccessKeyId = AccessKeyId,
        SecretAccessKey = SecretAccessKey,
        WebDavUrl = WebDavUrl,
        WebDavUsername = WebDavUsername,
        WebDavPassword = WebDavPassword,
        SyncPassword = SyncPassword,
        SyncMediaVault = SyncMediaVault,
        AutoSyncOnUnlock = AutoSyncOnUnlock,
        AllowInsecureLocalHttp = AllowInsecureLocalHttp,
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
    public int SchemaVersion { get; set; } = 1;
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
