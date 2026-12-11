using System.Security.Cryptography;
using System.Text;

namespace StealthWorkspace.Services;

internal static class MediaDirectorySelfTest
{
    internal static async Task RunAsync(string root, Action<bool,string,string> report)
    {
        const string main = "FolderMain#2026", decoy = "FolderDecoy#2026";
        string vaultPath = Path.Combine(root, "media-folders");
        var vault = new VaultService(vaultPath);
        var none = new HashSet<string>();
        void Check(bool ok, string name)
        {
            report(ok, "Media directory: " + name, "");
            if (!ok) throw new InvalidDataException(name);
        }
        async Task<bool> Rejected(Func<Task> op)
        {
            try { await op(); return false; }
            catch (InvalidOperationException) { return true; }
            catch (ArgumentException) { return true; }
        }
        try
        {
            await vault.InitializeVaultAsync(main);
            await vault.SetDecoyPasswordAsync(decoy);
            Check(!vault.UsesMediaFolderCatalog, "ordinary vault retains its folder-free format until first folder");
            long epoch = vault.CollectionEpoch;
            string top = await vault.CreateMediaFolderAsync("", "Holiday-Private", epoch, default);
            int EnvelopeVersion(string name)
            {
                byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(vaultPath, name)), null, DataProtectionScope.CurrentUser);
                try { using var json = System.Text.Json.JsonDocument.Parse(plain); return json.RootElement.GetProperty("Version").GetInt32(); }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            Check(EnvelopeVersion("system_catalog.dat") == VaultCatalog.KeyCredentialFoldersVersion &&
                EnvelopeVersion("system_catalog.dat.bak") == VaultCatalog.KeyCredentialFoldersVersion,
                "both catalog generations carry the downgrade barrier on the first folder commit");
            string child = await vault.CreateMediaFolderAsync(top, "Art-Private", epoch, default);
            Check(vault.UsesMediaFolderCatalog, "first folder promotes to the folder-aware catalog format");
            Check(await Rejected(() => vault.CreateMediaFolderAsync(top, "art-private", epoch, default)) &&
                await Rejected(() => vault.MoveMediaEntriesAsync(new HashSet<string> { top }, none, child, epoch, default)),
                "duplicate sibling and recursive move rejected");
            string path = Path.Combine(root, "folder-content.txt");
            var bytes = RandomNumberGenerator.GetBytes(73017);
            await File.WriteAllBytesAsync(path, bytes);
            await vault.ImportBatchAsync([path], false, null, default, child);
            var file = vault.VisibleItems.Single();
            string originalId = file.Id;
            string blob = Path.Combine(vaultPath, "MediaVault", file.StoredFileName);
            string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(blob)));
            await vault.MoveMediaEntriesAsync(none, new HashSet<string> { file.Id }, top, epoch, default);
            await vault.RenameItemAsync(file, "renamed.txt");
            await vault.RenameMediaFolderAsync(top, "Renamed-Private", epoch, default);
            Check(file.MediaFolderId == top && hash == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(blob))) &&
                file.ModifiedUtc != null, "move and rename leave encrypted payload unchanged");
            using (var stop = new CancellationTokenSource())
            {
                stop.Cancel();
                try { await vault.CopyMediaFilesAsync(new HashSet<string> { file.Id }, child, epoch, stop.Token); throw new InvalidDataException(); }
                catch (OperationCanceledException) {}
            }
            Check(vault.VisibleItems.Count == 1 && Directory.GetFiles(Path.GetDirectoryName(blob)!, "*.svault").Length == 1,
                "cancelled copy leaves one encrypted payload");
            await vault.CopyMediaFilesAsync(new HashSet<string> { file.Id }, child, epoch, default);
            var copy = vault.VisibleItems.Single(i => i.Id != originalId);
            using (var opened = vault.OpenDecryptedStream(copy))
                Check(copy.MediaFolderId == child && copy.StoredFileName != file.StoredFileName &&
                    SHA256.HashData(opened).SequenceEqual(SHA256.HashData(bytes)), "committed independent copy decrypts to exact source contents");
            string copyBlob = Path.Combine(vaultPath, "MediaVault", copy.StoredFileName);
            byte[] pristine = await File.ReadAllBytesAsync(copyBlob);
            byte[] corrupt = (byte[])pristine.Clone();
            corrupt[^1] ^= 0x40;
            await File.WriteAllBytesAsync(copyBlob, corrupt);
            bool rejected = false;
            try { await vault.CopyMediaFilesAsync(new HashSet<string> { file.Id, copy.Id }, "", epoch, default); }
            catch (Exception ex) when (ex is CryptographicException or IOException or InvalidDataException) { rejected = true; }
            finally { await File.WriteAllBytesAsync(copyBlob, pristine); }
            Check(rejected && vault.VisibleItems.Count == 2 && Directory.GetFiles(Path.GetDirectoryName(blob)!).Length == 2,
                "tampered second input rolls back entire batch and removes staged encrypted copies");
            Check(await Rejected(() => vault.DeleteEmptyMediaFoldersAsync(new HashSet<string> { top, child }, epoch, default)),
                "nonempty folder delete preserves contents");
            string backup = Path.Combine(root, "folders.swbackup");
            await vault.CreateBackupAsync(backup);
            var restored = new VaultService(Path.Combine(root, "restored-media-folders"));
            await restored.RestoreBackupAsync(backup);
            using (var credential = await restored.VerifyPasswordAsync(main)) Check(restored.ApplyUnlock(credential) &&
                restored.GetMediaFolders().Single(f => f.Id == child).Parent == top &&
                restored.VisibleItems.Single(i => i.Id == copy.Id).MediaFolderId == child, "backup restores nested placement and both payloads");
            restored.Lock();
            string transfer = Path.Combine(root, "folders.swtransfer");
            const string passphrase = "Transfer-Folder#2026";
            await vault.CreateTransferPackageAsync(transfer, passphrase);
            var transferred = new VaultService(Path.Combine(root, "transferred-media-folders"));
            await transferred.RestoreTransferPackageAsync(transfer, passphrase);
            using (var credential = await transferred.VerifyPasswordAsync(main))
                Check(transferred.ApplyUnlock(credential) && transferred.UsesMediaFolderCatalog &&
                    transferred.GetMediaFolders().Single(f => f.Id == child).Parent == top &&
                    transferred.VisibleItems.Single(i => i.Id == copy.Id).MediaFolderId == child, "portable migration preserves v4 and folder placement");
            transferred.Lock();
            await vault.DeleteItemsAsync([copy], null, default);
            await vault.DeleteEmptyMediaFoldersAsync(new HashSet<string> { child }, epoch, default);
            Check(vault.GetMediaFolders().Count == 1 && vault.VisibleItems.Single().Id == originalId, "removing copy and empty folder keeps original");
            vault.Lock();
            Check(vault.GetMediaFolders().Count == 0 && await Rejected(() => vault.RenameMediaFolderAsync(top, "locked", epoch, default)),
                "lock hides directory and rejects stale mutations");
            using (var credential = await vault.VerifyPasswordAsync(decoy)) Check(vault.ApplyUnlock(credential) &&
                vault.GetMediaFolders().Count == 0 && vault.VisibleItems.Count == 0, "decoy sees independent empty directory");
            string second = await vault.CreateMediaFolderAsync("", "Decoy-Private", vault.CollectionEpoch, default);
            vault.Lock();
            var reopened = new VaultService(vaultPath);
            using (var credential = await reopened.VerifyPasswordAsync(main)) Check(reopened.ApplyUnlock(credential) &&
                reopened.GetMediaFolders().Single().Id == top && reopened.VisibleItems.Single().MediaFolderId == top,
                "main placement survives relock and independent decoy mutation");
            reopened.Lock();
            using (var credential = await reopened.VerifyPasswordAsync(decoy)) Check(reopened.ApplyUnlock(credential) &&
                reopened.GetMediaFolders().Single().Id == second, "decoy placement survives restart");
            await reopened.DeleteEmptyMediaFoldersAsync(new HashSet<string> { second }, reopened.CollectionEpoch, default);
            Check(reopened.UsesMediaFolderCatalog && reopened.GetMediaFolders().Count == 0,
                "removing last folder in decoy cannot downgrade the catalog");
            reopened.Lock();
            var catalog = File.ReadAllBytes(Path.Combine(vaultPath, "system_catalog.dat"));
            Check(catalog.AsSpan().IndexOf(Encoding.UTF8.GetBytes("Renamed-Private")) < 0 &&
                catalog.AsSpan().IndexOf(Encoding.UTF8.GetBytes("Decoy-Private")) < 0, "raw catalog contains no plaintext folder names");
        }
        catch (Exception ex) { report(false, "Media directory isolated roundtrip", ex.GetType().Name + ": " + ex.Message); }
        finally { vault.Lock(); }
    }
}
