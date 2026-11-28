namespace StealthWorkspace.Services;

public sealed record BookmarkFolder(string Id, string ParentId, string Name, int? Position = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsTabGroup { get; init; }
    internal const string Other = "chrome-other-bookmarks";
    public override string ToString() => Name;
}
