namespace StealthWorkspace.Models;

public sealed record VaultViewState(string Search, int FilterIndex, string? SelectedId, int SortIndex = 0, string? BatchId = null)
{
    internal string? CollectionName { get; init; }
    internal long CollectionEpoch { get; init; }
    internal bool FolderView { get; init; }
    internal string? MediaFolderId { get; init; }
}

public sealed record MediaOpenRequest(VaultItem Item, IReadOnlyList<VaultItem> Items, VaultViewState? ReturnState, bool StartSlideshow = false);
