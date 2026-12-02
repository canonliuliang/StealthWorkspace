using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StealthWorkspace.Services;

internal static class VaultWebResourceSelfTest
{
    private const string Password = "PrivateWebFixture#123";

    // Simulate fragmented compressed/chunked browser responses. The stream has
    // neither a synchronous read path nor a usable Length or Position.
    private sealed class WebBody(byte[] data, Func<CancellationToken, Task>? beforeRead = null) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (beforeRead != null) await beforeRead(token);
            token.ThrowIfCancellationRequested();
            int count = Math.Min(Math.Min(buffer.Length, 40009), data.Length - _offset);
            data.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }
    }

    internal static async Task RunAsync(string root, Func<string, Func<Task>, Task> check)
    {
        static void Require(bool ok) { if (!ok) throw new InvalidOperationException("Web resource vault assertion failed"); }
        static async Task ExpectFailure(Task task)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(8)); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or OperationCanceledException or InvalidOperationException or UnauthorizedAccessException) { return; }
            throw new InvalidOperationException("Expected rejected import");
        }

        await check("Web vault: concurrent unknown/known streams deduplicate, persist, isolate spaces and hide origin", async () =>
        {
            string location = Path.Combine(root, "web-stream");
            string media = Path.Combine(location, "MediaVault");
            var vault = new VaultService(location);
            await vault.InitializeVaultAsync(Password, "DecoyPrivateWeb#123");
            byte[] bytes = RandomNumberGenerator.GetBytes(CryptoService.DefaultChunkSize * 2 + 137);
            byte[] marker = "SYNTHETIC-WEB-CONTENT-NOT-FOR-PLAINTEXT-DISK"u8.ToArray();
            marker.CopyTo(bytes, 0);
            const string source = "https://test-user:secret@Gallery.Example:8443/sensitive-article?token=dont-store#here";
            var results = await Task.WhenAll(vault.ImportWebResourceAsync(new WebBody(bytes), "picture.webp", source),
                vault.ImportWebResourceAsync(new WebBody(bytes), "other-name.webp", source, contentLength: bytes.Length));
            var created = results.Single(result => !result.IsDuplicate);
            Require(results.Single(result => result.IsDuplicate).Item.Id == created.Item.Id &&
                created.Item is { MediaType: "Image", SourceHost: "gallery.example", IsWebCollection: true } &&
                created.Item.FileSizeBytes == bytes.Length && created.Item.ContentSha256 == Convert.ToHexString(SHA256.HashData(bytes)));
            Require(Directory.EnumerateFiles(media).Single().EndsWith(".svault", StringComparison.Ordinal));
            foreach (string path in Directory.EnumerateFiles(location, "*", SearchOption.AllDirectories))
            {
                byte[] raw = File.ReadAllBytes(path);
                Require(raw.AsSpan().IndexOf(marker) < 0 && raw.AsSpan().IndexOf("gallery.example"u8) < 0);
            }
            byte[] clear = ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(location, "system_catalog.dat")), null, DataProtectionScope.CurrentUser);
            string catalog = Encoding.UTF8.GetString(clear);
            CryptographicOperations.ZeroMemory(clear);
            Require(!catalog.Contains("gallery.example") && !catalog.Contains("sensitive-article") && !catalog.Contains("dont-store") && !catalog.Contains("test-user"));
            vault.Lock();
            var reopened = new VaultService(location);
            Require(reopened.ApplyUnlock(reopened.VerifyPassword(Password)));
            using (var actual = reopened.OpenDecryptedStream(reopened.VisibleItems.Single()))
                Require(SHA256.HashData(actual).AsSpan().SequenceEqual(SHA256.HashData(bytes)));
            Require((await reopened.ImportWebResourceAsync(new WebBody(bytes), "copy.webp", "https://second.example/path")).IsDuplicate);
            Require(reopened.VisibleItems.Single().SourceHost == "gallery.example");
            reopened.Lock();
            Require(reopened.ApplyUnlock(reopened.VerifyPassword("DecoyPrivateWeb#123")));
            var decoy = await reopened.ImportWebResourceAsync(new WebBody(bytes), "copy.webp", null);
            Require(!decoy.IsDuplicate && decoy.Item.IsDecoy && decoy.Item.Id != created.Item.Id && decoy.Item.SourceHost == null);
            reopened.Lock();
        });

        await check("Web vault: bad lengths, empty bodies, cancellation and lock leave no partial resources", async () =>
        {
            string location = Path.Combine(root, "web-failures");
            var vault = new VaultService(location);
            await vault.InitializeVaultAsync(Password);
            byte[] bytes = [1, 2, 3];
            await ExpectFailure(vault.ImportWebResourceAsync(new WebBody(bytes), "short.bin", null, contentLength: 5));
            await ExpectFailure(vault.ImportWebResourceAsync(new WebBody(bytes), "long.bin", null, contentLength: 2));
            await ExpectFailure(vault.ImportWebResourceAsync(new WebBody([]), "empty.bin", null));
            foreach (bool lockVault in new[] { false, true })
            {
                using var cancellation = new CancellationTokenSource();
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int reads = 0;
                var body = new WebBody(new byte[CryptoService.DefaultChunkSize * 2], token =>
                {
                    if (++reads < 29) return Task.CompletedTask;
                    started.TrySetResult();
                    return Task.Delay(Timeout.Infinite, token);
                });
                var active = vault.ImportWebResourceAsync(body, "waiting.bin", null, cancellationToken: cancellation.Token);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Require(Directory.EnumerateFiles(Path.Combine(location, "MediaVault"), "*.part").Any());
                if (lockVault) vault.Lock(); else cancellation.Cancel();
                await ExpectFailure(active);
            }
            Require(vault.ApplyUnlock(vault.VerifyPassword(Password)));
            Require(vault.VisibleItems.Count == 0 && !Directory.EnumerateFiles(Path.Combine(location, "MediaVault")).Any());
            var emptyAttachment = await vault.ImportWebResourceAsync(new WebBody([]), "empty.txt", null, contentLength: 0, allowEmpty: true);
            Require(!emptyAttachment.IsDuplicate && emptyAttachment.Item.FileSizeBytes == 0);
            vault.Lock();
        });

        await check("Web vault: a 120-item burst commits 80 distinct, equal-sized files under colliding names", async () =>
        {
            string location = Path.Combine(root, "web-batch");
            var vault = new VaultService(location);
            await vault.InitializeVaultAsync(Password);
            var unique = Enumerable.Range(0, 80).Select(_ => RandomNumberGenerator.GetBytes(24 * 1024)).ToArray();
            string[] extensions = [".csv", ".xlsx", ".epub", ".odt", ".pptx", ".opus", ".svg", ".webp"];
            var saves = Enumerable.Range(0, 120).Select(i => vault.ImportWebResourceAsync(new WebBody(unique[i % unique.Length]),
                "same-name" + extensions[i % extensions.Length], "https://photos.example/", contentLength: unique[0].Length)).ToArray();
            var results = await Task.WhenAll(saves);
            Require(results.Count(result => result.IsDuplicate) == 40 && results.Select(result => result.Item.Id).Distinct().Count() == 80);
            Require(vault.VisibleItems.Count == 80 && Directory.EnumerateFiles(Path.Combine(location, "MediaVault")).Count() == 80);
            Require(vault.VisibleItems.Count(item => item.MediaType == "Document") == 50 &&
                vault.VisibleItems.Count(item => item.MediaType == "Audio") == 10 &&
                vault.VisibleItems.Count(item => item.MediaType == "Vector") == 10 &&
                vault.VisibleItems.Count(item => item.MediaType == "Image") == 10);
            vault.Lock();
        });

        await check("Web vault keeps transfers intact across brief catalog contention and rolls back cancellation, lock or persistent contention", async () =>
        {
            string location = Path.Combine(root, "web-catalog-sharing");
            string catalog = Path.Combine(location, "system_catalog.dat");
            var vault = new VaultService(location);
            await vault.InitializeVaultAsync(Password);
            await vault.ImportWebResourceAsync(new WebBody([0]), "seed.txt", null);

            async Task WaitForCatalogWrite(Task pending)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!pending.IsCompleted && !File.Exists(catalog + ".tmp"))
                    await Task.Delay(5, timeout.Token);
                if (pending.IsCompleted) await pending;
                Require(File.Exists(catalog + ".tmp"));
            }

            byte value = 0;
            foreach (var heldPath in new[] { catalog, catalog + ".bak" })
            {
                byte[] content = [++value];
                using var reader = File.Open(heldPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var pending = vault.ImportWebResourceAsync(new WebBody(content), "collected.txt", null, contentLength: 1);
                await WaitForCatalogWrite(pending);
                await Task.Delay(45);
                reader.Dispose();
                var (item, duplicate) = await pending;
                using var clear = vault.OpenDecryptedStream(item);
                Require(!duplicate && clear.ReadByte() == content[0] && clear.ReadByte() == -1);
            }

            using (var reader = File.Open(catalog, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                using var cancel = new CancellationTokenSource();
                var pending = vault.ImportWebResourceAsync(new WebBody([9]), "cancelled.txt", null, cancellationToken: cancel.Token);
                await WaitForCatalogWrite(pending);
                cancel.Cancel();
                try { await pending; throw new InvalidOperationException("Cancelled catalog commit succeeded"); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }

                try
                {
                    await vault.ImportWebResourceAsync(new WebBody([10]), "busy.txt", null).WaitAsync(TimeSpan.FromSeconds(5));
                    throw new InvalidOperationException("Busy catalog commit succeeded");
                }
                catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { }

                var whileLocking = vault.ImportWebResourceAsync(new WebBody([11]), "locked.txt", null);
                await WaitForCatalogWrite(whileLocking);
                vault.Lock();
                try { await whileLocking; throw new InvalidOperationException("Locked catalog commit succeeded"); }
                catch (OperationCanceledException) when (!vault.IsUnlocked) { }
            }
            Require(!File.Exists(catalog + ".tmp") && Directory.EnumerateFiles(Path.Combine(location, "MediaVault")).Count() == 3);
            var reopened = new VaultService(location);
            Require(reopened.ApplyUnlock(reopened.VerifyPassword(Password)) && reopened.VisibleItems.Count == 3);
            reopened.Lock();
        });

        await check("Web vault: legacy equal-sized items, atomic metadata rollback and damaged-duplicate recovery", async () =>
        {
            string location = Path.Combine(root, "web-legacy");
            var vault = new VaultService(location);
            await vault.InitializeVaultAsync(Password);
            string sample = Path.Combine(root, "existing-audio.opus");
            byte[] bytes = RandomNumberGenerator.GetBytes(5000);
            File.WriteAllBytes(sample, bytes);
            var local = await vault.ImportFileAsync(sample, false);
            bytes[0] ^= 0x80;
            string spreadsheet = Path.Combine(root, "existing-sheet.xlsx");
            File.WriteAllBytes(spreadsheet, bytes);
            var sameSize = await vault.ImportFileAsync(spreadsheet, false);
            vault.Lock();
            string catalog = Path.Combine(location, "system_catalog.dat");
            var oldCatalog = SelfTest.LegacyFixtureCatalog(File.ReadAllBytes(catalog), Password);
            foreach (var entry in oldCatalog.Items) { entry.ContentSha256 = null; entry.MediaType = "Other"; }
            byte[] clear = JsonSerializer.SerializeToUtf8Bytes(oldCatalog);
            File.WriteAllBytes(catalog, ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser));
            CryptographicOperations.ZeroMemory(clear);
            var reopened = new VaultService(location);
            Require(reopened.ApplyUnlock(reopened.VerifyPassword(Password)));
            Require(reopened.VisibleItems.Single(item => item.Id == local.Id).MediaType == "Audio" &&
                reopened.VisibleItems.Single(item => item.Id == sameSize.Id).MediaType == "Document");
            var sheet = reopened.VisibleItems.Single(item => item.Id == sameSize.Id);
            await Task.WhenAll(reopened.MediaUpgrade, reopened.RenameItemAsync(sheet, "legacy-sheet.xlsx"));
            var persisted = SelfTest.LegacyFixtureCatalog(File.ReadAllBytes(catalog), Password);
            Require(!persisted.NeedsMediaUpgrade && persisted.Items.Single(item => item.Id == sheet.Id).OriginalFileName == "legacy-sheet.xlsx");
            // Fault injection takes over the staging path only after all real catalog writers finish.
            Directory.CreateDirectory(catalog + ".tmp");
            try
            {
                await ExpectFailure(reopened.ImportWebResourceAsync(new WebBody(bytes), "duplicate.png", "https://example.org/handle"));
                Require(reopened.VisibleItems.All(item => item.ContentSha256 == null && !item.IsWebCollection && item.SourceHost == null));
                await ExpectFailure(reopened.ImportWebResourceAsync(new WebBody([12, 4]), "new.bin", null));
            }
            finally { Directory.Delete(catalog + ".tmp", false); }
            Require(Directory.EnumerateFiles(Path.Combine(location, "MediaVault")).Count() == 2);
            var matched = await reopened.ImportWebResourceAsync(new WebBody(bytes), "duplicate.png", "https://example.org/search?x=1");
            Require(matched.IsDuplicate && matched.Item.Id == sameSize.Id && matched.Item.SourceHost == "example.org");
            Require(reopened.VisibleItems.All(item => item.ContentSha256 != null) && !reopened.VisibleItems.Single(item => item.Id == local.Id).IsWebCollection);
            string damagedPath = Path.Combine(location, "MediaVault", matched.Item.StoredFileName);
            byte[] damaged = File.ReadAllBytes(damagedPath);
            damaged[^1] ^= 0x40;
            File.WriteAllBytes(damagedPath, damaged);
            var replacement = await reopened.ImportWebResourceAsync(new WebBody(bytes), "recovered.png", "https://example.org/");
            Require(!replacement.IsDuplicate && reopened.VisibleItems.Count == 3 && replacement.Item.Id != matched.Item.Id);
            using var verified = reopened.OpenDecryptedStream(replacement.Item);
            Require(SHA256.HashData(verified).AsSpan().SequenceEqual(SHA256.HashData(bytes)));
            reopened.Lock();
        });

        await check("Encrypted collections merge across batches, preserve other references, isolate spaces and restore with backups", async () =>
        {
            const string main = "PrivateCollection-Café", other = "PrivateCollection-Archive";
            const string decoyPassword = "CollectionDecoy#123";
            string location = Path.Combine(root, "web-collections");
            var vault = new VaultService(location);
            await vault.InitializeVaultAsync(Password, decoyPassword);
            var a = (await vault.ImportWebResourceAsync(new WebBody([1]), "a.txt", null)).Item;
            var b = (await vault.ImportWebResourceAsync(new WebBody([2]), "b.txt", null)).Item;
            var c = (await vault.ImportWebResourceAsync(new WebBody([3]), "c.txt", null)).Item;
            a.Tags = "existing-tags-Fixture";
            Require(vault.GetCollectionNames().Length == 0 && VaultService.NormalizeCollectionName("forbidden\u202e") == null);
            var initial = await vault.SaveCollectionAsync("  PrivateCollection-Cafe\u0301 ", [a.Id, a.Id, b.Id, "missing"]);
            var merged = await vault.SaveCollectionAsync(main.ToUpperInvariant(), [b.Id, c.Id]);
            Require(initial is { AddedCount: 2, TotalCount: 2, Merged: false } && initial.Name == main &&
                merged is { AddedCount: 1, TotalCount: 3, Merged: true } && merged.Name == main);
            await Task.WhenAll(vault.SaveCollectionAsync(other, [a.Id]), vault.SaveCollectionAsync(other, [c.Id]));
            Require(a.IsInCollection(other) && c.IsInCollection(other) && !b.IsInCollection(other));
            var repeat = await vault.SaveCollectionAsync(main, [a.Id, a.Id]);
            Require(repeat is { AddedCount: 0, TotalCount: 3 } && a.Tags == "existing-tags-Fixture");

            string catalog = Path.Combine(location, "system_catalog.dat");
            Directory.CreateDirectory(catalog + ".tmp");
            try
            {
                await ExpectFailure(vault.SaveCollectionAsync("PrivateCollection-Failed", [a.Id, b.Id]));
                await ExpectFailure(vault.ForgetCollectionAsync(main));
                Require(vault.GetCollectionNames().Length == 2 && new[] { a, b, c }.All(i => i.IsInCollection(main)));
            }
            finally { Directory.Delete(catalog + ".tmp", false); }
            byte[] envelope = ProtectedData.Unprotect(File.ReadAllBytes(catalog), null, DataProtectionScope.CurrentUser);
            try { Require(envelope.AsSpan().IndexOf("PrivateCollection-"u8) < 0); }
            finally { CryptographicOperations.ZeroMemory(envelope); }

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var transfer = vault.ImportWebResourceAsync(new WebBody([4], async token =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }), "hold.txt", null);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var stale = vault.SaveCollectionAsync("PrivateCollection-Stale", [a.Id]);
            vault.Lock();
            await ExpectFailure(transfer);
            await ExpectFailure(stale);
            Require(vault.GetCollectionNames().Length == 0);
            await ExpectFailure(vault.SaveCollectionAsync(main, [a.Id]));

            var reopened = new VaultService(location);
            Require(reopened.ApplyUnlock(reopened.VerifyPassword(decoyPassword)) && reopened.GetCollectionNames().Length == 0);
            await ExpectFailure(reopened.SaveCollectionAsync(main, [a.Id]));
            var local = (await reopened.ImportWebResourceAsync(new WebBody([1]), "private.txt", null)).Item;
            await reopened.SaveCollectionAsync(main, [local.Id]);
            Require(reopened.VisibleItems.Count == 1 && reopened.GetCollectionNames().SequenceEqual([main]));
            reopened.Lock();
            Require(reopened.ApplyUnlock(reopened.VerifyPassword(Password)) && reopened.GetCollectionNames().Length == 2);
            string backup = Path.Combine(root, "private-collections.swbackup");
            await reopened.CreateBackupAsync(backup);
            reopened.Lock();

            var restored = new VaultService(Path.Combine(root, "web-collections-restored"));
            await restored.RestoreBackupAsync(backup);
            Require(restored.ApplyUnlock(restored.VerifyPassword(Password)));
            Require(restored.VisibleItems.Count(i => i.IsInCollection(main)) == 3 &&
                restored.VisibleItems.Count(i => i.IsInCollection(other)) == 2 &&
                restored.VisibleItems.Single(i => i.Id == a.Id).Tags == "existing-tags-Fixture");
            Require(await restored.ForgetCollectionAsync(main) == 3 && restored.VisibleItems.Count == 3 &&
                restored.GetCollectionNames().SequenceEqual([other]));
            using (var file = restored.OpenDecryptedStream(restored.VisibleItems.Single(i => i.Id == a.Id)))
                Require(file.ReadByte() == 1);
            restored.Lock();
            Require(restored.ApplyUnlock(restored.VerifyPassword(decoyPassword)) && restored.GetCollectionNames().SequenceEqual([main]));
            restored.Lock();
        });
    }
}
