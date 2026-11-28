namespace StealthWorkspace.Models;

public sealed record VaultViewState(string Search, int FilterIndex, string? SelectedId, int SortIndex = 0, string? BatchId = null)
{
    internal string? CollectionName { get; init; }
    internal double? ScrollOffset { get; init; }
    internal long CollectionEpoch { get; init; }
}

public sealed record MediaOpenRequest(VaultItem Item, IReadOnlyList<VaultItem> Items, VaultViewState? ReturnState);
