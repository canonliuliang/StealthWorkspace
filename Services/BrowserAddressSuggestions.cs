using System.Collections.Immutable;
using StealthWorkspace.Models;

namespace StealthWorkspace.Services;

internal static class BrowserAddressSuggestions
{
    private const int RowLimit = 8;

    // A collection that fits in one dropdown is cheaper to scan directly.
    // Larger collections can skip rows already ruled out during this edit.
    internal static EditSession? ForBookmarkCount(int count, EditSession? current) =>
        count > RowLimit ? current ?? new EditSession() : null;

    // Reuse a completely scanned, small matching set as a query narrows.
    // History remains live across tabs and is checked on every keystroke.
    internal sealed class EditSession
    {
        private ImmutableList<BookmarkItem>? _source;
        private ImmutableList<BookmarkItem>? _deepScan;
        private string _query = "";
        private BookmarkItem[] _previous = new BookmarkItem[RowLimit];
        private BookmarkItem[] _current = new BookmarkItem[RowLimit];
        private int _previousCount, _currentCount;
        private int _scannedThrough;
        private bool _narrowing;

        // Successive prefixes usually keep several of the same top results.
        // Keep only one dropdown's worth, for the lifetime of this address edit.
        private readonly (BookmarkItem? Item, string? Title, BrowserAddressSuggestion? Row)[] _rows =
            new (BookmarkItem?, string?, BrowserAddressSuggestion?)[RowLimit];
        private int _nextRow;
        internal BrowserAddressSuggestion? BookmarkRow(BookmarkItem item)
        {
            foreach (var entry in _rows)
                if (ReferenceEquals(entry.Item, item) && entry.Title == item.Title) return entry.Row;
            var row = CreateRow(item.Title, item.Url, true);
            _rows[_nextRow] = (item, item.Title, row);
            _nextRow = (_nextRow + 1) % _rows.Length;
            return row;
        }

        internal bool TryGetRanges(IEnumerable<BookmarkItem> bookmarks, string query,
            out ReadOnlySpan<BookmarkItem> prior, out ReadOnlySpan<BookmarkItem> tail)
        {
            prior = tail = default;
            _currentCount = 0;
            _narrowing = ReferenceEquals(_source, bookmarks) && query.StartsWith(_query, StringComparison.Ordinal);
            if (_narrowing && _source != null)
            {
                prior = _previous.AsSpan(0, _previousCount);
                if (_scannedThrough == _source.Count) return true;
                // Partial snapshots are saved only for large immutable lists.
                tail = BookmarkFilter.SequentialRows(_source).AsSpan(_scannedThrough);
                return true;
            }
            var rows = ReferenceEquals(_deepScan, bookmarks) && _deepScan != null
                ? BookmarkFilter.FullScan(_deepScan) : BookmarkFilter.AvailableRows(bookmarks);
            if (rows is not BookmarkItem[] array) return false;
            tail = array;
            return true;
        }

        internal void Match(BookmarkItem item)
        {
            if (_currentCount < _current.Length) _current[_currentCount] = item;
            _currentCount++;
        }

        internal void Finish(IEnumerable<BookmarkItem> bookmarks, string query, int inspected, bool complete)
        {
            if (bookmarks is not ImmutableList<BookmarkItem> snapshot) return;
            if (inspected >= 512) _deepScan = snapshot;
            if (query.Length == 0 || char.IsHighSurrogate(query[^1]) || _currentCount > _current.Length) return;
            if (_narrowing && inspected < _previousCount) return;
            int through = _narrowing ? _scannedThrough + inspected - _previousCount : inspected;
            if (!complete && (snapshot.Count < 4096 || through < 512)) return;
            _scannedThrough = complete ? snapshot.Count : through;
            (_previous, _current) = (_current, _previous);
            _source = snapshot;
            _query = query;
            _previousCount = _currentCount;
        }
    }

    private static BrowserAddressSuggestion? CreateRow(string title, string url, bool bookmark)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0) return null;
        string target = uri.AbsoluteUri;
        return new BrowserAddressSuggestion { Title = string.IsNullOrWhiteSpace(title) ? uri.Host : title,
            Detail = (bookmark ? "收藏 · " : "本次会话 · ") + target, Input = target, Target = target,
            Glyph = bookmark ? "\uE734" : "\uE81C" };
    }

    internal static IReadOnlyList<BrowserAddressSuggestion> Get(string text, IEnumerable<BookmarkItem> bookmarks,
        IEnumerable<HistorySessionItem> history, Func<string, string> search, EditSession? edit = null)
    {
        string query = text.Trim();
        var result = new List<BrowserAddressSuggestion>(RowLimit);
        if (query.Length > 0 && BrowserAddress.Resolve(query, search, out bool isSearch) is { } target)
        {
            result.Add(new BrowserAddressSuggestion { Title = isSearch ? $"搜索“{query}”" : "访问 " + target.Host,
                Detail = isSearch ? "使用当前搜索引擎" : target.AbsoluteUri, Input = query, Target = target.AbsoluteUri,
                Glyph = isSearch ? "\uE721" : "\uE774" });
        }

        bool Matches(string title, string url) => query.Length == 0 ||
            title.Contains(query, StringComparison.OrdinalIgnoreCase) || url.Contains(query, StringComparison.OrdinalIgnoreCase);

        void Add(BrowserAddressSuggestion? match)
        {
            if (match == null) return;
            foreach (var row in result)
                if (row.Target == match.Target) return;
            result.Add(match);
        }
        int inspected = 0;
        bool AddBookmark(BookmarkItem bookmark)
        {
            edit?.Match(bookmark);
            Add(edit == null ? CreateRow(bookmark.Title, bookmark.Url, true) : edit.BookmarkRow(bookmark));
            return result.Count == RowLimit;
        }

        bool Scan(ReadOnlySpan<BookmarkItem> rows)
        {
            for (int i = 0; i < rows.Length; i++)
            {
                var bookmark = rows[i];
                if (!Matches(bookmark.Title, bookmark.Url) || !AddBookmark(bookmark)) continue;
                inspected += i + 1;
                return false;
            }
            inspected += rows.Length;
            return true;
        }

        bool complete = true;
        if (edit != null && edit.TryGetRanges(bookmarks, query, out var prior, out var tail))
            complete = Scan(prior) && Scan(tail);
        else
            foreach (var bookmark in BookmarkFilter.AvailableRows(bookmarks))
            {
                inspected++;
                if (Matches(bookmark.Title, bookmark.Url) && AddBookmark(bookmark)) { complete = false; break; }
            }
        edit?.Finish(bookmarks, query, inspected, complete);
        if (!complete) return result;
        foreach (var item in history)
        {
            if (Matches(item.Title, item.Url)) Add(CreateRow(item.Title, item.Url, false));
            if (result.Count == RowLimit) break;
        }
        return result;
    }
}
