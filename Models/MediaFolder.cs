using System.Collections.Immutable;

namespace StealthWorkspace.Models;

internal sealed record MediaFolder(string Id, string Parent, string Name, DateTime ModifiedUtc);

internal sealed record MediaDirectory(ImmutableList<MediaFolder> Folders)
{
    internal static MediaDirectory Empty { get; } = new([]);
}

public sealed record MediaEntry
{
    internal MediaFolder? Folder { get; init; }
    public VaultItem? File { get; init; }
    public string Id => Folder?.Id ?? File!.Id;
    public string Name { get; init; } = "";
    public string Glyph => File?.DisplayIconGlyph ?? "";
    public Microsoft.UI.Xaml.Visibility FolderIconVisibility => Folder == null ?
        Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
    public string Detail => Folder == null ? File!.DisplaySize : "文件夹";
    internal DateTime Modified => Folder?.ModifiedUtc ?? File!.ModifiedUtc ?? File.ImportedAt.ToUniversalTime();
    public override string ToString() => Name;
}
