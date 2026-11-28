using System;
using System.ComponentModel;
using System.Text.Json.Serialization;

namespace StealthWorkspace.Models;

public class VaultItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string OriginalFileName { get; set; } = string.Empty;
    public string StoredFileName { get; set; } = string.Empty;
    public string FileExtension { get; set; } = string.Empty;
    public string MediaType { get; set; } = "Video";
    public long FileSizeBytes { get; set; }
    public DateTime ImportedAt { get; set; } = DateTime.Now;
    public string Tags { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Collections.Immutable.ImmutableList<string>? CollectionNames { get; set; }
    internal bool IsInCollection(string name) =>
        CollectionNames?.Contains(name, StringComparer.OrdinalIgnoreCase) == true;
    public bool IsDecoy { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContentSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsWebCollection { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceHost { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? SourceIconPng { get; set; }

    [JsonIgnore]
    public Microsoft.UI.Xaml.Visibility ExtensionVisibility => MediaType is "Image" or "Video" or "Audio"
        ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    [JsonIgnore]
    public string DisplayDuration { get; private set; } = "";

    [JsonIgnore]
    public Microsoft.UI.Xaml.Visibility DurationVisibility => DisplayDuration.Length > 0
        ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    internal void SetVideoDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return;
        string text = duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{duration.Minutes}:{duration.Seconds:00}";
        if (text == DisplayDuration) return;
        DisplayDuration = text;
        PropertyChanged?.Invoke(this, new(nameof(DisplayDuration)));
        PropertyChanged?.Invoke(this, new(nameof(DurationVisibility)));
    }

    internal VaultItem CopyForCatalog() => (VaultItem)MemberwiseClone();

    internal void NotifyNameChanged() => PropertyChanged?.Invoke(this, new(nameof(OriginalFileName)));
    internal void NotifySourceChanged() => PropertyChanged?.Invoke(this, new(nameof(SourceHost)));

    [JsonIgnore]
    public string MimeType => (FileExtension ?? "").ToLowerInvariant() switch
    {
        ".mkv" => "video/x-matroska",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        ".avi" => "video/x-msvideo",
        ".wmv" => "video/x-ms-wmv",
        ".ts" => "video/mp2t",
        ".flv" => "video/x-flv",
        ".mp3" => "audio/mpeg",
        ".m4a" => "audio/mp4",
        ".aac" => "audio/aac",
        ".flac" => "audio/flac",
        ".wav" => "audio/wav",
        ".ogg" or ".opus" => "audio/ogg",
        _ => "video/mp4"
    };

    [JsonIgnore]
    public string DisplaySize
    {
        get
        {
            if (FileSizeBytes < 1024) return $"{FileSizeBytes} B";
            if (FileSizeBytes < 1024 * 1024) return $"{FileSizeBytes / 1024.0:F1} KB";
            if (FileSizeBytes < 1024 * 1024 * 1024) return $"{FileSizeBytes / (1024.0 * 1024.0):F1} MB";
            return $"{FileSizeBytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        }
    }

    [JsonIgnore]
    public string FormattedDate => ImportedAt.ToString("yyyy-MM-dd HH:mm");

    [JsonIgnore]
    public string DisplayIconGlyph => MediaType switch
    {
        "Video" => "\uE714", // Video icon
        "Image" or "Vector" => "\uEB9F", // Image icon
        "Audio" => "\uE8D6",
        _ => "\uE8A5"       // File icon
    };
}
