using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace StealthWorkspace.Services;

/// <summary>
/// Seekable, read-only <see cref="Stream"/> over an encrypted vault file that decrypts
/// chunks on demand. This is what allows 4K/high-bitrate media to play without ever
/// materialising the whole file in RAM (the previous implementation decrypted entire
/// videos into memory and could easily throw OutOfMemoryException) and without writing
/// any plaintext to disk.
/// Wrap with <c>AsRandomAccessStream()</c> when passing to WinRT media APIs.
/// </summary>
public sealed class VaultMediaStream : Stream
{

    private readonly FileStream _file;
    private readonly VaultFileHeader _header;
    private readonly byte[] _fileKey;
    private readonly AesGcm _aes;
    private readonly object _gate = new();

    private sealed class ChunkSlot
    {
        internal int Index = -1;
        internal long LastUse;
        internal byte[]? Buffer;
    }
    private readonly ChunkSlot[] _slots = [new(), new(), new(), new()];
    private long _clock;
    private byte[]? _cipherScratch;
    private int _chunkBufferLength;
    private long _position;
    private bool _disposed;
    private bool _cryptoReleased;
    private readonly CancellationToken _session;
    private readonly CancellationTokenRegistration _revocation;

    public VaultMediaStream(string encryptedFilePath, byte[] masterKey)
        : this(OpenFile(encryptedFilePath), masterKey)
    {
    }

    internal static FileStream OpenFile(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
        bufferSize: 64 * 1024, FileOptions.RandomAccess);

    internal VaultMediaStream(FileStream file, byte[] masterKey, CancellationToken session = default)
    {
        _file = file;
        try
        {
            if (masterKey == null || masterKey.Length != CryptoService.KeySize)
                throw new ArgumentException("Invalid vault key.", nameof(masterKey));
            _header = CryptoService.ReadHeader(_file);
            _fileKey = _header.Format == VaultFileFormat.V2
                ? CryptoService.DeriveFileKey(masterKey, _header.FileSalt)
                : (byte[])masterKey.Clone();
            _aes = new AesGcm(_fileKey, CryptoService.TagSize);
            _session = session;
            _revocation = session.UnsafeRegister(static state => ((VaultMediaStream)state!).ReleaseCrypto(), this);
        }
        catch
        {
            _file.Dispose();
            throw;
        }
    }

    public VaultFileFormat Format => _header.Format;
    public int ChunkSize => _header.ChunkSize;

    internal void ValidateItem(Models.VaultItem item, Action checkSession)
    {
        CryptoService.ValidateItemHeader(item, _header);
        if (item.FileSaltHex != null || item.ContentSha256 is not string expected) return;
        string salt = Convert.ToHexString(_header.FileSalt);
        if (Format == VaultFileFormat.V2 && item.VerifiedLegacyPayload is { } known &&
            known.Salt == salt && known.Digest == expected) return;

        // Check the catalog digest on this same read handle before any bytes are
        // returned to a player. Historical V1 records have no authenticated salt.
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int i = 0; i < _header.ChunkCount; i++)
        {
            checkSession();
            lock (_gate)
            {
                ThrowIfDisposed();
                digest.AppendData(GetChunk(i), 0, GetChunkPlainLength(i));
            }
        }
        CryptoService.ValidateContentDigest(expected, digest.GetHashAndReset());
        if (Format == VaultFileFormat.V2)
            item.VerifiedLegacyPayload = new(expected, salt);
    }

    internal void ValidateItemHeader(Models.VaultItem item) => CryptoService.ValidateItemHeader(item, _header);

    public override bool CanRead => !_disposed && !_session.IsCancellationRequested;
    public override bool CanSeek => CanRead;
    public override bool CanWrite => false;

    public override long Length
    {
        get
        {
            ThrowIfDisposed();
            return _header.PlainLength;
        }
    }

    public override long Position
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return _position;
            }
        }
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (offset < 0 || count < 0 || offset > buffer.Length - count)
            throw new ArgumentOutOfRangeException(nameof(offset));

        lock (_gate)
        {
            ThrowIfDisposed();
            if (count == 0 || _position >= _header.PlainLength) return 0;

            var (chunkIndex, offsetInChunk) = LocateChunk(_position);
            int total = 0;
            while (count > 0 && _position < _header.PlainLength)
            {
                ThrowIfDisposed();
                byte[] chunk = GetChunk(chunkIndex);
                int available = GetChunkPlainLength(chunkIndex) - offsetInChunk;
                if (available <= 0) break;

                int toCopy = Math.Min(available, count);
                Buffer.BlockCopy(chunk, offsetInChunk, buffer, offset, toCopy);
                _position += toCopy;
                offset += toCopy;
                count -= toCopy;
                total += toCopy;
                chunkIndex++;
                offsetInChunk = 0;
            }

            return total;
        }
    }

    private (int Index, int Offset) LocateChunk(long position)
    {
        var records = _header.ChunkTable;
        if (records == null) return ((int)(position / _header.ChunkSize), (int)(position % _header.ChunkSize));

        // V1 can contain short interior records. Subtract the per-record framing
        // from the indexed ciphertext offsets to find their plaintext positions.
        long PlainStart(int index) => records[index].Offset - _header.DataOffset - (long)index * CryptoService.RecordHeaderSize;
        int low = 0, high = records.Length - 1;
        while (low < high)
        {
            int middle = low + (high - low + 1) / 2;
            if (PlainStart(middle) <= position) low = middle;
            else high = middle - 1;
        }
        return (low, (int)(position - PlainStart(low)));
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _header.PlainLength + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            if (target < 0) throw new IOException("尝试定位到文件开头之前。");
            _position = target;
            return _position;
        }
    }

    public override void Flush()
    {
        // read-only stream
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private byte[] GetChunk(int index)
    {
        ChunkSlot slot = _slots[0];
        foreach (var candidate in _slots)
        {
            if (candidate.Index == index)
            {
                candidate.LastUse = ++_clock;
                return candidate.Buffer!;
            }
            if (candidate.LastUse < slot.LastUse) slot = candidate;
        }
        slot.Index = -1;
        int needed = Math.Max(1, (int)Math.Min(_header.ChunkSize, _header.PlainLength));
        _chunkBufferLength = needed;
        if (slot.Buffer == null)
            slot.Buffer = ArrayPool<byte>.Shared.Rent(needed);
        else
            CryptographicOperations.ZeroMemory(slot.Buffer.AsSpan(0, needed));
        _cipherScratch ??= ArrayPool<byte>.Shared.Rent(needed);
        try { CryptoService.DecryptChunkInto(_file, _aes, _header, index, slot.Buffer, _cipherScratch); }
        catch { CryptographicOperations.ZeroMemory(slot.Buffer.AsSpan(0, needed)); throw; }
        slot.Index = index;
        slot.LastUse = ++_clock;
        return slot.Buffer;
    }

    private int GetChunkPlainLength(int index)
    {
        if ((uint)index >= (uint)_header.ChunkCount) throw new ArgumentOutOfRangeException(nameof(index));
        if (_header.ChunkTable != null) return _header.ChunkTable[index].Length;
        long plainBefore = (long)index * _header.ChunkSize;
        return (int)Math.Min(_header.ChunkSize, _header.PlainLength - plainBefore);
    }

    private void ReleaseCrypto()
    {
        lock (_gate)
        {
            if (_cryptoReleased) return;
            _cryptoReleased = true;
            int clearLen = _chunkBufferLength;
            foreach (var slot in _slots)
            {
                if (slot.Buffer != null)
                {
                    CryptographicOperations.ZeroMemory(slot.Buffer.AsSpan(0, clearLen));
                    ArrayPool<byte>.Shared.Return(slot.Buffer);
                    slot.Buffer = null;
                }
            }
            if (_cipherScratch != null)
            {
                CryptographicOperations.ZeroMemory(_cipherScratch.AsSpan(0, clearLen));
                ArrayPool<byte>.Shared.Return(_cipherScratch);
                _cipherScratch = null;
            }
            CryptographicOperations.ZeroMemory(_fileKey);
            _aes.Dispose();
        }
    }

    protected override void Dispose(bool disposing)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (disposing)
            {
                _revocation.Unregister();
                ReleaseCrypto();
                _file.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed || _session.IsCancellationRequested) throw new ObjectDisposedException(nameof(VaultMediaStream));
    }
}
