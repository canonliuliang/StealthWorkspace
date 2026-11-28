using System.Collections.Immutable;
using System.Text;
using StealthWorkspace.Models;

namespace StealthWorkspace.Services;

public partial class VaultService
{
    internal sealed record CollectionSaveResult(string Name, int AddedCount, int TotalCount, bool Merged);
    internal const int CollectionNameLimit = 80;
    internal event Action? CollectionsChanged;
    internal long CollectionEpoch => CaptureUnlockEpoch();

    internal static string? NormalizeCollectionName(string? input)
    {
        string? name = input?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > CollectionNameLimit ||
            name.Any(c => char.IsControl(c) || c is '\u061c' or '\u200e' or '\u200f' or
                >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')) return null;
        try
        {
            string normalized = name.Normalize(NormalizationForm.FormC);
            return normalized.Length <= CollectionNameLimit ? normalized : null;
        }
        catch (ArgumentException) { return null; }
    }

    internal string[] GetCollectionNames()
    {
        lock (_sync)
        {
            if (!_isUnlocked || _config == null) return [];
            return CurrentItemListLocked(_isDecoyMode).SelectMany(i => i.CollectionNames ?? [])
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
    }

    internal Task<CollectionSaveResult> SaveCollectionAsync(string name, IReadOnlyCollection<string> itemIds,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        return ChangeCollectionAsync(name, itemIds, token);
    }

    internal async Task<int> ForgetCollectionAsync(string name, CancellationToken token = default)
    {
        var result = await ChangeCollectionAsync(name, null, token).ConfigureAwait(false);
        return result.TotalCount;
    }

    // Membership lives inside each encrypted media entry. Removing the last
    // reference naturally retires a collection and never opens a media file.
    private async Task<CollectionSaveResult> ChangeCollectionAsync(string requestedName, IReadOnlyCollection<string>? itemIds,
        CancellationToken token)
    {
        long epoch = CaptureUnlockEpoch();
        string name = NormalizeCollectionName(requestedName) ?? throw new ArgumentException("请输入有效的收藏集名称。");
        var ids = itemIds?.ToHashSet(StringComparer.Ordinal);
        using var lease = await EnterMutationAsync(token).ConfigureAwait(false);
        VaultConfig candidate;
        List<VaultItem> current;
        var changes = new Dictionary<VaultItem, ImmutableList<string>?>();
        bool decoy;
        int existing = 0, matched = 0;
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            RequireUnlockEpoch(epoch);
            decoy = _isDecoyMode;
            current = CurrentItemListLocked(decoy);
            // Keep the spelling already displayed for a case-insensitive merge.
            name = current.SelectMany(i => i.CollectionNames ?? [])
                .FirstOrDefault(value => string.Equals(name, value, StringComparison.OrdinalIgnoreCase)) ?? name;
            foreach (var item in current)
            {
                bool member = item.IsInCollection(name);
                if (member) existing++;
                if (ids == null)
                {
                    if (!member) continue;
                    var remaining = item.CollectionNames!.RemoveAll(value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase));
                    changes.Add(item, remaining.Count == 0 ? null : remaining);
                }
                else if (ids.Contains(item.Id))
                {
                    matched++;
                    if (!member) changes.Add(item, (item.CollectionNames ?? []).Add(name));
                }
            }
            if (ids != null && matched == 0) throw new InvalidOperationException("这批文件已从当前媒体库移除。");
            if (changes.Count == 0) return new(name, 0, existing, existing > 0);

            var staged = new List<VaultItem>(current.Count);
            foreach (var item in current)
            {
                if (!changes.TryGetValue(item, out var names)) { staged.Add(item); continue; }
                var copy = item.CopyForCatalog();
                copy.CollectionNames = names;
                staged.Add(copy);
            }
            candidate = _config!.Snapshot();
            if (decoy) candidate.DecoyItems = staged; else candidate.Items = staged;
        }
        await CommitSnapshotAsync(candidate, epoch, token, () =>
        {
            foreach (var (item, names) in changes) item.CollectionNames = names;
            if (decoy) candidate.DecoyItems = current; else candidate.Items = current;
        }).ConfigureAwait(false);
        OnUiContext(() => { if (IsCurrentUnlockSession(epoch, decoy)) CollectionsChanged?.Invoke(); });
        return ids == null ? new(name, 0, existing, true) :
            new(name, changes.Count, existing + changes.Count, existing > 0);
    }
}
