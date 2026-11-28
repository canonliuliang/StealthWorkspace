namespace StealthWorkspace.Models;

internal enum BrowserResourceKind { Image, Video, Audio, Document }

internal sealed class BrowserResourceAccessException(string message) : IOException(message) { }

// These values belong to one live document. Never serialize them into settings,
// download history or vault metadata. A signed resource URL can contain a secret.
internal sealed class BrowserPageResource
{
    internal required BrowserResourceDocument Document { get; init; }
    internal required string[] Addresses { get; init; }
    internal string? LoadedImage { get; init; }
    internal int PreviewId { get; init; }
    internal int PlayerId { get; init; }
    internal bool NetworkMedia { get; init; }
    public string Key => Addresses[0];
    public required string DisplayName { get; init; }
    public required BrowserResourceKind Kind { get; init; }
    // The page's natural dimensions describe the displayed version. An
    // original declared by the author can have entirely different dimensions.
    public int Width { get; init; }
    public int Height { get; init; }
    public byte[]? ThumbnailBytes => Document.ThumbnailFor(PreviewId);
    public bool HasOriginalCandidate { get; init; }
    public bool HasDeclaredOriginal { get; init; }
    public bool HasVerifiedOriginal => HasOriginalCandidate && Document.HasVerifiedOriginal(Key);
    public Task<byte[]?> GetThumbnailAsync(CancellationToken token) =>
        PreviewId == 0 ? Task.FromResult<byte[]?>(null) : Document.GetThumbnailAsync(this, token);
    public Task<byte[]?> GetPreviewAsync(CancellationToken token) => Document.GetPreviewAsync(this, token);
}

internal sealed record BrowserResourceSnapshot(IReadOnlyList<BrowserPageResource> Items, bool Truncated);

internal sealed class BrowserResourceDocument(object owner, ulong navigationId, string address, string frameId, int contextId,
    CancellationToken lifetime, Func<BrowserPageResource, bool, CancellationToken, Task<byte[]?>> readPreview)
{
    internal object Owner { get; } = owner;
    internal ulong NavigationId { get; } = navigationId;
    internal string Address { get; } = address;
    internal string FrameId { get; } = frameId;
    internal int ContextId { get; } = contextId;
    internal CancellationToken Lifetime { get; } = lifetime;
    // Cache only the small metadata needed to validate originals in Chromium's
    // top-frame resource cache. It is populated only if an image is selected.
    internal Task<Dictionary<string, (string Mime, long Size)>>? CachedImages { get; set; }
    internal long CachedImagesAt { get; set; }
    private readonly Dictionary<int, byte[]> _previews = new();
    private readonly Queue<int> _previewOrder = new();
    private readonly HashSet<string> _verifiedOriginals = new(StringComparer.Ordinal);
    private readonly Queue<string> _verificationOrder = new();
    private readonly SemaphoreSlim _expandedPreview = new(1, 1);
    private int _previewBytes;

    internal byte[]? ThumbnailFor(int id)
    {
        if (Lifetime.IsCancellationRequested) return null;
        lock (_previews) return _previews.GetValueOrDefault(id);
    }

    internal int[] CachedPreviewIds()
    {
        lock (_previews) return [.. _previews.Keys];
    }

    internal void StoreThumbnail(int id, byte[] bytes)
    {
        if (id == 0) return;
        lock (_previews)
        {
            if (!_previews.TryAdd(id, bytes)) return;
            _previewOrder.Enqueue(id);
            _previewBytes += bytes.Length;
            while (_previewOrder.Count > 64 || _previewBytes > 512 * 1024)
                if (_previews.Remove(_previewOrder.Dequeue(), out var removed)) _previewBytes -= removed.Length;
        }
    }

    internal async Task<byte[]?> GetThumbnailAsync(BrowserPageResource item, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Lifetime.ThrowIfCancellationRequested();
        if (ThumbnailFor(item.PreviewId) is { } cached) return cached;
        var bytes = await readPreview(item, false, token);
        token.ThrowIfCancellationRequested();
        Lifetime.ThrowIfCancellationRequested();
        if (bytes != null) StoreThumbnail(item.PreviewId, bytes);
        return bytes;
    }

    // The expanded image belongs only to the currently opened preview.
    internal async Task<byte[]?> GetPreviewAsync(BrowserPageResource item, CancellationToken token)
    {
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime);
        await _expandedPreview.WaitAsync(pending.Token);
        try { return await readPreview(item, true, pending.Token); }
        finally { _expandedPreview.Release(); }
    }

    internal bool HasVerifiedOriginal(string key)
    {
        if (Lifetime.IsCancellationRequested) return false;
        lock (_verifiedOriginals) return _verifiedOriginals.Contains(key);
    }

    internal void MarkOriginalVerified(string key)
    {
        lock (_verifiedOriginals)
        {
            if (!_verifiedOriginals.Add(key)) return;
            _verificationOrder.Enqueue(key);
            if (_verificationOrder.Count > 256) _verifiedOriginals.Remove(_verificationOrder.Dequeue());
        }
    }
}
