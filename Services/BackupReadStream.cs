using System.Security.Cryptography;

namespace StealthWorkspace.Services;

// Header validation and the remaining copy consume one forward-only inflater.
internal sealed class BackupReadStream(Stream source, long limit, Stream? copy = null,
    IncrementalHash? hash = null, Action<int>? progress = null) : Stream
{
    private long _read;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _read; set => throw new NotSupportedException(); }
    private int Allowed(int count) => (int)Math.Min(count, limit - _read < count ? limit - _read + 1 : count);
    private void Account(int count)
    {
        if (count > limit - _read) throw new InvalidDataException("备份条目解压后超过允许长度。");
        _read += count;
        if (count > 0) progress?.Invoke(count);
    }
    public override int Read(Span<byte> buffer)
    {
        int n = source.Read(buffer[..Allowed(buffer.Length)]);
        Account(n);
        hash?.AppendData(buffer[..n]);
        copy?.Write(buffer[..n]);
        return n;
    }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        int n = await source.ReadAsync(buffer[..Allowed(buffer.Length)], token).ConfigureAwait(false);
        Account(n);
        hash?.AppendData(buffer.Span[..n]);
        if (copy != null) await copy.WriteAsync(buffer[..n], token).ConfigureAwait(false);
        return n;
    }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
