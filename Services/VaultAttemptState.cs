using System.Security.Cryptography;
using System.Text.Json;

namespace StealthWorkspace.Services;

// The first two properties and DPAPI entropy also read the RC3.8.0 ledger.
internal sealed record VaultAttemptState(int Failures, DateTime Until, long? StartedTick = null, int DelaySeconds = 0)
{
    private const int MaximumDelay = 3600;
    private const int MaximumFailures = 10;
    private static readonly byte[] Entropy = "StealthWorkspace.Unlock.v1"u8.ToArray();
    internal static readonly VaultAttemptState Empty = new(0, DateTime.MinValue);

    internal static Mutex OpenVerificationMutex(string vaultRoot)
    {
        string identity = SafeFileSystem.ResolvePath(vaultRoot).ToUpperInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)));
        return new Mutex(false, "StealthWorkspace.Unlock." + hash,
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
    }

    internal VaultAttemptState Next() => ForFailures(Math.Min(Failures + 1, MaximumFailures));

    internal static int DelayFor(int failures) => failures switch
    {
        < 3 => 0, 3 => 5, 4 => 15, 5 => 30, 6 => 60, 7 => 120, 8 => 300, 9 => 900, _ => MaximumDelay
    };

    private static VaultAttemptState ForFailures(int failures)
    {
        int seconds = DelayFor(failures);
        return new(failures, DateTime.UtcNow.AddSeconds(seconds), Environment.TickCount64, seconds);
    }

    internal int RemainingSeconds()
    {
        long tick = Environment.TickCount64;
        if (StartedTick is long start && tick >= start)
            return Math.Max(0, DelaySeconds - (int)Math.Min(MaximumDelay, (tick - start) / 1000));
        return (int)Math.Clamp(Math.Ceiling((Until - DateTime.UtcNow).TotalSeconds), 0, MaximumDelay);
    }

    internal static VaultAttemptState Read(string path, bool repair = false)
    {
        try
        {
            byte[] bytes = SafeFileSystem.ReadBoundedFile(path, 4096);
            byte[] plain = ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser);
            try
            {
                var state = JsonSerializer.Deserialize<VaultAttemptState>(plain) ?? throw new InvalidDataException();
                if (state.Failures is < 0 or > MaximumFailures || state.DelaySeconds is < 0 or > MaximumDelay ||
                    state.StartedTick < 0) throw new InvalidDataException();
                return state;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (FileNotFoundException) { return Empty; }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException or JsonException)
        {
            // Persist a single bounded recovery wait under the verification mutex.
            AppLog.Warn("解锁等待记录损坏，已启用保护等待。", ex);
            if (!repair) return Empty;
            var state = ForFailures(MaximumFailures);
            state.Write(path);
            return state;
        }
    }

    internal void Write(string path)
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(this);
        try
        {
            byte[] protectedState = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            SafeFileSystem.WriteWorkspaceFileAtomically(path, protectedState);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
