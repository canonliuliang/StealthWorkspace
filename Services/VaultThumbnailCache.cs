using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media.Imaging;
using StealthWorkspace.Models;
using Windows.Graphics.Imaging;

namespace StealthWorkspace.Services;

/// <summary>
/// Bounded, memory-only LRU cache for small decrypted gallery thumbnails (BGRA8 premultiplied).
/// Eliminates redundant disk I/O, AES-GCM decryption, and WIC/Skia decoding when scrolling
/// or returning from the viewer. Cryptographically zeroes every buffer on eviction, removal,
/// space switch, or vault lock.
/// </summary>
internal static class VaultThumbnailCache
{
    private const int MaxEntries = 96;
    private const long MaxTotalBytes = 24L * 1024 * 1024; // 24 MiB cap
    private const int MaxSingleEntryBytes = 1024 * 1024;  // 1 MiB per thumbnail max (400x400x4 = 640 KB)

    private sealed class CacheEntry
    {
        internal required string Key;
        internal required string ItemId;
        internal required int Width;
        internal required int Height;
        internal required byte[] Pixels;
        internal LinkedListNode<CacheEntry>? Node;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, CacheEntry> Map = new(StringComparer.Ordinal);
    private static readonly LinkedList<CacheEntry> Lru = new();
    private static long _totalBytes;
    private static bool _hooked;

    internal static int CachedCount { get { lock (Gate) return Map.Count; } }
    internal static long CachedBytes { get { lock (Gate) return _totalBytes; } }

    internal static void EnsureVaultHooks()
    {
        if (_hooked) return;
        lock (Gate)
        {
            if (_hooked) return;
            _hooked = true;
            VaultService.Instance.Locked += Clear;
            VaultService.Instance.Unlocked += Clear;
        }
    }

    internal static string BuildKey(VaultItem item) => $"{item.Id}:{item.FileSizeBytes}";

    internal static bool TryGetCopy(string key, out int width, out int height, out byte[]? pixelsCopy)
    {
        lock (Gate)
        {
            if (Map.TryGetValue(key, out var entry))
            {
                if (entry.Node != null)
                {
                    Lru.Remove(entry.Node);
                    Lru.AddFirst(entry.Node);
                }
                width = entry.Width;
                height = entry.Height;
                pixelsCopy = GC.AllocateUninitializedArray<byte>(entry.Pixels.Length);
                Buffer.BlockCopy(entry.Pixels, 0, pixelsCopy, 0, entry.Pixels.Length);
                return true;
            }
        }
        width = 0;
        height = 0;
        pixelsCopy = null;
        return false;
    }

    internal static void Store(string key, string itemId, int width, int height, byte[] pixels)
    {
        if (width <= 0 || height <= 0 || pixels.Length == 0 || pixels.Length > MaxSingleEntryBytes)
            return;
        if (!VaultService.Instance.IsUnlocked) return;
        EnsureVaultHooks();

        lock (Gate)
        {
            if (Map.TryGetValue(key, out var existing))
            {
                RemoveEntryLocked(existing);
            }

            while ((Map.Count >= MaxEntries || _totalBytes + pixels.Length > MaxTotalBytes) && Lru.Last is { } tail)
            {
                RemoveEntryLocked(tail.Value);
            }

            var copy = GC.AllocateUninitializedArray<byte>(pixels.Length);
            Buffer.BlockCopy(pixels, 0, copy, 0, pixels.Length);
            var entry = new CacheEntry
            {
                Key = key,
                ItemId = itemId,
                Width = width,
                Height = height,
                Pixels = copy
            };
            entry.Node = Lru.AddFirst(entry);
            Map[key] = entry;
            _totalBytes += copy.Length;
        }
    }

    internal static void StoreFromSoftwareBitmap(VaultItem item, SoftwareBitmap bitmap)
    {
        if (bitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8 ||
            bitmap.BitmapAlphaMode != BitmapAlphaMode.Premultiplied)
            return;
        int w = bitmap.PixelWidth;
        int h = bitmap.PixelHeight;
        long byteLen = (long)w * h * 4;
        if (w <= 0 || h <= 0 || byteLen <= 0 || byteLen > MaxSingleEntryBytes) return;

        byte[] pixels = GC.AllocateUninitializedArray<byte>((int)byteLen);
        try
        {
            bitmap.CopyToBuffer(pixels.AsBuffer());
            Store(BuildKey(item), item.Id, w, h, pixels);
        }
        catch { }
        finally
        {
            CryptographicOperations.ZeroMemory(pixels);
        }
    }

    internal static async Task<SoftwareBitmapSource?> TryCreateSourceAsync(VaultItem item, CancellationToken token)
    {
        if (!VaultService.Instance.IsUnlocked) return null;
        if (!TryGetCopy(BuildKey(item), out int width, out int height, out byte[]? pixels) || pixels == null)
            return null;

        try
        {
            token.ThrowIfCancellationRequested();
            var bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                pixels.AsBuffer(),
                BitmapPixelFormat.Bgra8,
                width,
                height,
                BitmapAlphaMode.Premultiplied);
            return await VaultImageDecoder.CreateSourceAsync(bitmap, token);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pixels);
        }
    }

    internal static void RemoveByItemId(string itemId)
    {
        if (string.IsNullOrEmpty(itemId)) return;
        lock (Gate)
        {
            List<CacheEntry>? toRemove = null;
            foreach (var entry in Map.Values)
            {
                if (string.Equals(entry.ItemId, itemId, StringComparison.Ordinal))
                    (toRemove ??= []).Add(entry);
            }
            if (toRemove != null)
            {
                foreach (var entry in toRemove) RemoveEntryLocked(entry);
            }
        }
    }

    internal static void Clear()
    {
        lock (Gate)
        {
            foreach (var entry in Map.Values)
            {
                CryptographicOperations.ZeroMemory(entry.Pixels);
            }
            Map.Clear();
            Lru.Clear();
            _totalBytes = 0;
        }
    }

    private static void RemoveEntryLocked(CacheEntry entry)
    {
        Map.Remove(entry.Key);
        if (entry.Node != null)
        {
            Lru.Remove(entry.Node);
            entry.Node = null;
        }
        _totalBytes -= entry.Pixels.Length;
        if (_totalBytes < 0) _totalBytes = 0;
        CryptographicOperations.ZeroMemory(entry.Pixels);
    }
}
