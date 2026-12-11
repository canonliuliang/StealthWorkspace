using System.Diagnostics;

namespace StealthWorkspace.Services;

internal static class VaultAttemptSelfTest
{
    internal static async Task RunAsync(string root, Func<string, Func<Task>, Task> check, Action<bool, string, string> report)
    {
        string directory = Path.Combine(root, "attempt-policy");
        string path = Path.Combine(directory, "unlock-state.dat");
        const string master = "Primary fixture phrase", secondary = "Secondary fixture phrase";
        var vault = new VaultService(directory);
        static void Require(bool value)
        {
            if (!value) throw new InvalidOperationException("Synthetic attempt-policy assertion failed.");
        }
        await check("Unlock: reject short new secrets and count Unicode scalar values", async () =>
        {
            Require(!VaultService.HasNewPasswordLength(string.Concat(Enumerable.Repeat("🔐", 14))));
            Require(VaultService.HasNewPasswordLength(string.Concat(Enumerable.Repeat("🔐", 15))));
            try { await vault.InitializeVaultAsync("Old#86"); }
            catch (ArgumentException) { Require(!vault.HasVault); return; }
            throw new InvalidOperationException("Short new secret was accepted.");
        });
        await check("Unlock: durable budget shared across instances, secondary success preserves earlier failures", async () =>
        {
            await vault.InitializeVaultAsync(master, secondary);
            vault.Lock();
            var reopenedBeforeFailure = new VaultService(directory);
            using var wrong = vault.VerifyPassword("deliberately unrelated fixture value");
            Require(wrong.Status == VaultUnlockStatus.WrongPassword && VaultAttemptState.Read(path).Failures == 1);
            using var decoy = reopenedBeforeFailure.VerifyPassword(secondary);
            Require(decoy.Status == VaultUnlockStatus.Success && decoy.IsDecoy && VaultAttemptState.Read(path).Failures == 1);
            var clock = Stopwatch.StartNew();
            using var good = vault.VerifyPassword(master);
            clock.Stop();
            Require(good.Status == VaultUnlockStatus.Success && !good.IsDecoy && VaultAttemptState.Read(path).Failures == 0);
            report(true, $"Unlock: known primary verification {clock.Elapsed.TotalMilliseconds:F1} ms (single sample)", "");
        });
        await check("Unlock: concurrent vault owner blocks verification without changing its attempt budget", () =>
        {
            using var owner = VaultAttemptState.OpenVerificationMutex(directory);
            Require(owner.WaitOne(0));
            try
            {
                var before = VaultAttemptState.Read(path);
                using var blocked = Task.Factory.StartNew(() => vault.VerifyPassword(master), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();
                Require(blocked.Status == VaultUnlockStatus.Error && blocked.Key == null && VaultAttemptState.Read(path) == before);
            }
            finally { owner.ReleaseMutex(); }
            return Task.CompletedTask;
        });
        await check("Unlock: progressive delays and no KDF result for a known credential during cooldown", () =>
        {
            int[] expected = [0, 0, 5, 15, 30, 60, 120, 300, 900, 3600];
            Require(expected.SequenceEqual(Enumerable.Range(1, expected.Length).Select(VaultAttemptState.DelayFor)));
            // The stale UTC deadline simulates an advanced wall clock within the same boot.
            var state = new VaultAttemptState(5, DateTime.UtcNow.AddMinutes(-1), Environment.TickCount64, 30);
            state.Write(path);
            var clock = Stopwatch.StartNew();
            using var blocked = vault.VerifyPassword(master);
            clock.Stop();
            Require(blocked.Status == VaultUnlockStatus.LockedOut && blocked.Key == null &&
                blocked.RetryAfterSeconds is > 0 and <= 30 && VaultAttemptState.Read(path) == state);
            report(true, $"Unlock: fixed cooldown rejection {clock.Elapsed.TotalMilliseconds:F1} ms; status {blocked.Status}; retry {blocked.RetryAfterSeconds}s (single sample)", "");
            return Task.CompletedTask;
        });
        await check("Unlock: unreadable attempt ledger fails closed, and damage imposes one bounded recovery wait", () =>
        {
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var unavailable = vault.VerifyPassword(master))
                Require(unavailable.Status == VaultUnlockStatus.Error && unavailable.Key == null);
            File.WriteAllBytes(path, new byte[4097]);
            using var damaged = vault.VerifyPassword(master);
            var repaired = VaultAttemptState.Read(path);
            using var again = new VaultService(directory).VerifyPassword(secondary);
            Require(damaged.Status == VaultUnlockStatus.LockedOut && again.Status == VaultUnlockStatus.LockedOut &&
                repaired.Failures == 10 && repaired.RemainingSeconds() > 0 && VaultAttemptState.Read(path) == repaired);
            VaultAttemptState.Empty.Write(path);
            return Task.CompletedTask;
        });
        await check("Unlock: master rotation requires current, matching primary proof", async () =>
        {
            using var valid = vault.VerifyPassword(master);
            Require(vault.ApplyUnlock(valid));
            using var stale = vault.VerifyPassword(master);
            vault.Lock();
            Require(vault.ApplyUnlock(vault.VerifyPassword(master)));
            var another = new VaultService(directory);
            foreach (var proof in new[] { stale, another.VerifyPassword(master), vault.VerifyPassword(secondary), valid })
            {
                bool denied = false;
                try { await vault.ChangeMasterPasswordAsync("Replacement primary fixture", proof); }
                catch (UnauthorizedAccessException) { denied = true; }
                Require(denied && proof.Key == null);
            }
            vault.Lock();
        });
        await check("Unlock: old secondary password change observes the same cooldown as the lock page", async () =>
        {
            using var valid = vault.VerifyPassword(master);
            Require(vault.ApplyUnlock(valid));
            new VaultAttemptState(5, DateTime.UtcNow.AddSeconds(30), Environment.TickCount64, 30).Write(path);
            try { await vault.SetDecoyPasswordAsync("Replacement fixture phrase", secondary); }
            catch (UnauthorizedAccessException) { Require(vault.IsUnlocked && !vault.IsDecoyMode); return; }
            throw new InvalidOperationException("Password change proceeded during cooldown.");
        });
        vault.Lock();
    }
}
