using System.Security.Cryptography;

namespace StealthWorkspace.Services;

public enum VaultUnlockStatus
{
    Success, WrongPassword, LockedOut, NoVault, Corrupted, Error
}

/// <summary>A single-use verification result. Dispose results that are not applied.</summary>
public sealed class VaultUnlockResult : IDisposable
{
    internal VaultUnlockResult() { }

    public VaultUnlockStatus Status { get; internal init; } = VaultUnlockStatus.Error;
    public bool IsDecoy { get; internal init; }
    public int RetryAfterSeconds { get; internal init; }
    public string Message { get; internal init; } = string.Empty;
    private VaultService? _owner;
    internal VaultService? Owner => Volatile.Read(ref _owner);
    internal long Epoch { get; init; }
    internal long IssuedAt { get; init; }

    // Access for the owning service and its zeroization checks. Update only under the owner's state lock.
    internal byte[]? Key { get; private set; }
    internal VaultUnlockResult(VaultService owner, long epoch, long timestamp, bool decoy, byte[] key)
    {
        Status = VaultUnlockStatus.Success;
        _owner = owner;
        Epoch = epoch;
        IssuedAt = timestamp;
        IsDecoy = decoy;
        Key = key;
    }

    internal byte[]? DetachKey()
    {
        var key = Key;
        Key = null;
        Volatile.Write(ref _owner, null);
        return key;
    }

    internal void ForgetKey() => Dispose();
    public void Dispose() => Owner?.DiscardUnlockProof(this);
}

public partial class VaultService
{
    private readonly object _verificationGate = new();
    internal static readonly TimeSpan UnlockProofLifetime = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _proofTime;
    private VaultUnlockResult? _pendingProof;
    private ITimer? _proofExpiry;
    private long _unlockEpoch;
    private string ThrottlePath => Path.Combine(_vaultRoot, "unlock-state.dat");
    private VaultAttemptState _attemptState = VaultAttemptState.Empty;
    internal int UnlockRetryAfterSeconds => Volatile.Read(ref _attemptState).RemainingSeconds();

    private void LoadThrottle()
    {
        try { _attemptState = VaultAttemptState.Read(ThrottlePath); }
        catch (Exception ex)
        {
            _attemptState = VaultAttemptState.Empty;
            AppLog.Warn("读取解锁等待状态失败", ex);
        }
    }

    // All pending-proof state is owned by this vault and accessed under _sync.
    private VaultUnlockResult IssueUnlockProof(bool decoy, byte[] key)
    {
        RevokePendingUnlockProof();
        var proof = new VaultUnlockResult(this, _unlockEpoch, _proofTime.GetTimestamp(), decoy, key);
        _pendingProof = proof;
        try
        {
            _proofExpiry = _proofTime.CreateTimer(static state => ((VaultUnlockResult)state!).Dispose(),
                proof, UnlockProofLifetime, Timeout.InfiniteTimeSpan);
            return proof;
        }
        catch
        {
            RevokePendingUnlockProof();
            throw;
        }
    }

    private void RevokePendingUnlockProof()
    {
        var key = _pendingProof?.DetachKey();
        if (key != null) CryptographicOperations.ZeroMemory(key);
        _pendingProof = null;
        _proofExpiry?.Dispose();
        _proofExpiry = null;
    }

    internal void DiscardUnlockProof(VaultUnlockResult proof)
    {
        lock (_sync)
            if (ReferenceEquals(_pendingProof, proof)) RevokePendingUnlockProof();
    }

    private bool ProofIsCurrent(VaultUnlockResult proof) =>
        proof.Epoch == _unlockEpoch &&
        _proofTime.GetElapsedTime(proof.IssuedAt) < UnlockProofLifetime;

    private byte[]? ConsumeUnlockProof(VaultUnlockResult proof)
    {
        if (!ReferenceEquals(_pendingProof, proof) || !ReferenceEquals(proof.Owner, this)) return null;
        var key = ProofIsCurrent(proof) ? proof.DetachKey() : null;
        RevokePendingUnlockProof();
        return key;
    }

    // A named mutex has thread affinity. This lease and all credential verification under it stay synchronous.
    private sealed class PasswordAttempt(VaultService vault, Mutex owner, VaultAttemptState prior, VaultAttemptState pending) : IDisposable
    {
        internal VaultUnlockResult Reject() => FailureResult(pending);
        internal void Accept(bool secondary) => vault.PersistAttemptState(secondary ? prior : VaultAttemptState.Empty);
        public void Dispose()
        {
            try { owner.ReleaseMutex(); }
            finally { owner.Dispose(); }
        }
    }

    private void PersistAttemptState(VaultAttemptState state)
    {
        state.Write(ThrottlePath);
        Volatile.Write(ref _attemptState, state);
    }

    private PasswordAttempt? BeginPasswordAttempt(out VaultUnlockResult? denial)
    {
        Mutex? mutex = VaultAttemptState.OpenVerificationMutex(_vaultRoot);
        bool acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
            {
                denial = new() { Status = VaultUnlockStatus.Error, Message = "保险箱正在验证密码，请稍后重试。" };
                return null;
            }
            var prior = VaultAttemptState.Read(ThrottlePath, repair: true);
            Volatile.Write(ref _attemptState, prior);
            if (prior.RemainingSeconds() is > 0 and var remaining)
            {
                denial = LockedOut(remaining);
                return null;
            }
            var pending = prior.Next();
            PersistAttemptState(pending);
            var lease = new PasswordAttempt(this, mutex, prior, pending);
            mutex = null;
            denial = null;
            return lease;
        }
        finally
        {
            if (mutex != null)
            {
                if (acquired) mutex.ReleaseMutex();
                mutex.Dispose();
            }
        }
    }

    // A recovery verifier authorizes only the pending reset. It must never mint a vault-unlock proof.
    private void VerifyResetRecoveryCredential(Func<bool> verifiesPrimaryReset)
    {
        lock (_verificationGate)
        {
            lock (_sync) RevokePendingUnlockProof();
            using var attempt = BeginPasswordAttempt(out var denial);
            if (attempt == null) throw new UnauthorizedAccessException(denial!.Message);
            if (!verifiesPrimaryReset()) throw new UnauthorizedAccessException(attempt.Reject().Message);
            attempt.Accept(secondary: false);
        }
    }

    private sealed record UnlockSnapshot(long Epoch, string RealSalt, string RealHash, int Iterations,
        string DecoySalt, string DecoyHash, int DecoyIterations, VaultCatalog? Envelope);

    private long CaptureUnlockEpoch()
    {
        lock (_sync) return _unlockEpoch;
    }

    /// <summary>Captures this request before scheduling, so a later lock also revokes queued work.</summary>
    public Task<VaultUnlockResult> VerifyPasswordAsync(string password)
    {
        long requestedEpoch = CaptureUnlockEpoch();
        return Task.Run(() => VerifyPasswordCore(password, requestedEpoch));
    }

    /// <summary>Run off the UI thread. Capture before waiting for another password attempt.</summary>
    public VaultUnlockResult VerifyPassword(string password) => VerifyPasswordCore(password, CaptureUnlockEpoch());

    private VaultUnlockResult VerifyPasswordCore(string password, long requestedEpoch)
    {
        lock (_verificationGate)
        {
            byte[]? key = null;
            try
            {
                // Recovery can change the catalog after a file handle is released.
                // Take the password snapshot after this attempt, off the UI thread.
                if (!IsUnlocked && _mutationGate.Wait(0))
                {
                    try
                    {
                        bool deferred = _primaryReadDeferred;
                        RecoverPendingOperations();
                        if (deferred && !_primaryReadDeferred) UpgradeLegacyCatalog();
                    }
                    finally { _mutationGate.Release(); }
                }
                UnlockSnapshot snapshot;
                lock (_sync)
                {
                    if (_unlockEpoch != requestedEpoch)
                        return new() { Status = VaultUnlockStatus.Error, Message = "保险箱状态已改变，请重新解锁。" };
                    if (_corrupted)
                        return new() { Status = VaultUnlockStatus.Corrupted, Message = "保险箱配置损坏，无法验证密码。" };
                    if (_config == null || !HasVaultCore)
                        return new() { Status = VaultUnlockStatus.NoVault, Message = "尚未创建保险箱。" };
                    if (string.IsNullOrEmpty(password))
                        return new() { Status = VaultUnlockStatus.WrongPassword, Message = "请输入密码。" };
                    RevokePendingUnlockProof();
                    snapshot = new(requestedEpoch, _config.RealSaltHex, _config.RealHashHex, _config.Iterations,
                        _config.Envelope?.Slots[1].Salt ?? _config.DecoySaltHex, _config.DecoyHashHex, _config.Envelope?.Slots[1].Iterations ?? _config.DecoyIterations, _config.Envelope);
                }

                // Commit before deriving either key so interruption cannot discard an attempt.
                using var attempt = BeginPasswordAttempt(out var denial);
                if (attempt == null) return denial!;
                if (password.Length > 1024) return attempt.Reject();

                key = CryptoService.DeriveKey(password, Convert.FromHexString(snapshot.RealSalt), snapshot.Iterations);
                bool realMatch = snapshot.Envelope?.MatchesKey(0, key)
                    ?? CryptoService.VerifyKeyHash(key, snapshot.RealHash);
                byte[] second = CryptoService.DeriveKey(password, IsHexSalt(snapshot.DecoySalt)
                    ? Convert.FromHexString(snapshot.DecoySalt) : new byte[CryptoService.SaltSize],
                    snapshot.DecoyIterations > 0 ? snapshot.DecoyIterations : CryptoService.DefaultIterations);
                bool decoy;
                try
                {
                    bool secondMatch = snapshot.Envelope?.MatchesKey(1, second)
                        ?? CryptoService.VerifyKeyHash(second, snapshot.DecoyHash);
                    decoy = secondMatch && !realMatch;
                    if (decoy) (key, second) = (second, key);
                }
                finally { CryptographicOperations.ZeroMemory(second); }
                bool matched = realMatch || decoy;

                lock (_sync)
                    if (!MatchesUnlockSnapshot(snapshot))
                        return new() { Status = VaultUnlockStatus.Error, Message = "保险箱状态已改变，请重新解锁。" };
                if (!matched) return attempt.Reject();
                // Secondary success must not replenish the primary attempt budget.
                attempt.Accept(secondary: decoy);
                lock (_sync)
                {
                    if (!MatchesUnlockSnapshot(snapshot))
                        return new() { Status = VaultUnlockStatus.Error, Message = "保险箱状态已改变，请重新解锁。" };
                    var result = IssueUnlockProof(decoy, key);
                    key = null; // Ownership transfers to the single-use result.
                    return result;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("保险箱密码验证失败", ex);
                return new() { Status = VaultUnlockStatus.Error, Message = "保险箱数据不可用。" };
            }
            finally
            {
                if (key != null) CryptographicOperations.ZeroMemory(key);
            }
        }
    }

    private bool MatchesUnlockSnapshot(UnlockSnapshot snap) => !_corrupted && _config != null &&
        _unlockEpoch == snap.Epoch && ReferenceEquals(_config.Envelope, snap.Envelope) &&
        _config.RealHashHex == snap.RealHash && _config.DecoyHashHex == snap.DecoyHash && _config.RealSaltHex == snap.RealSalt &&
        (_config.Envelope?.Slots[1].Salt ?? _config.DecoySaltHex) == snap.DecoySalt &&
        _config.Iterations == snap.Iterations && (_config.Envelope?.Slots[1].Iterations ?? _config.DecoyIterations) == snap.DecoyIterations;

    /// <summary>Applies a result once; a later lock or a changed key rejects the older result.</summary>
    public bool ApplyUnlock(VaultUnlockResult result, bool deferMediaUpgrade = false)
    {
        using var proof = result;
        byte[]? key = null;
        bool applied = false;
        try
        {
            if (result == null || result.Status != VaultUnlockStatus.Success) return false;
            VaultConfig? opened = null;
            VaultCatalog? envelope;
            lock (_sync)
            {
                if (_corrupted || _config == null) return false;
                key = ConsumeUnlockProof(result);
                if (key == null) return false;
                envelope = _config.Envelope;
            }
            if (envelope != null)
            {
                opened = envelope.OpenWithKey(result.IsDecoy ? 1 : 0, key);
                SanitizeConfig(opened);
            }
            lock (_sync)
            {
                if (!ReferenceEquals(envelope, _config?.Envelope) || !ProofIsCurrent(result) || _corrupted || _config == null)
                    return false;
                string expected = result.IsDecoy ? _config.DecoyHashHex : _config.RealHashHex;
                if (opened != null) _config = opened;
                else if (!CryptoService.VerifyKeyHash(key, expected)) return false;
                ReplaceCurrentKey(key);
                key = null;
                AdvanceUnlockEpoch();
                _isUnlocked = true;
                _isDecoyMode = result.IsDecoy;
                applied = true;
            }
            if (_mutationGate.Wait(0))
            {
                try
                {
                    RecoverPendingOperations();
                    UpgradeAuthenticatedCatalog();
                }
                catch (Exception ex) { AppLog.Warn("解锁后的目录恢复或升级未完成", ex); }
                finally { _mutationGate.Release(); }
            }
            PublishVaultState(unlocked: true);
            if (!deferMediaUpgrade) StartMediaUpgrade();
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error("应用解锁状态失败", ex);
            return applied;
        }
        finally
        {
            if (key != null) CryptographicOperations.ZeroMemory(key);
        }
    }

    public void Lock()
    {
        bool wasUnlocked;
        lock (_sync)
        {
            AdvanceUnlockEpoch(); // Also revoke verification currently running while already locked.
            wasUnlocked = _isUnlocked;
            _isUnlocked = false;
            _isDecoyMode = false;
            if (_config?.Envelope is { } sealedCatalog) _config = sealedCatalog.LockedView();
            if (_currentKey != null)
            {
                CryptographicOperations.ZeroMemory(_currentKey);
                _currentKey = null;
            }
        }
        PublishVaultState(unlocked: false, notify: wasUnlocked);
    }

    private static VaultUnlockResult FailureResult(VaultAttemptState state) =>
        state.RemainingSeconds() is > 0 and var remaining ? LockedOut(remaining)
            : new() { Status = VaultUnlockStatus.WrongPassword, Message = "密码错误，请重试。" };

    private static VaultUnlockResult LockedOut(int seconds) => new()
    {
        Status = VaultUnlockStatus.LockedOut, RetryAfterSeconds = seconds, Message = $"尝试次数过多，请在 {seconds} 秒后重试。"
    };
}
