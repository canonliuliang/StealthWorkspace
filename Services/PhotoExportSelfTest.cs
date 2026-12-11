using System.Buffers.Binary;
using System.Text;

namespace StealthWorkspace.Services;

internal static class PhotoExportSelfTest
{
    // A 3 × 5 synthetic JPEG with EXIF orientation 6, camera make/model and GPS latitude/longitude.
    private const string Fixture = "/9j/4AAQSkZJRgABAQAAAQABAAD/4QDMRXhpZgAATU0AKgAAAAgABAEPAAIAAAAQAAAAPgEQAAIAAAAPAAAATgESAAMAAAABAAYAAIglAAQAAAABAAAAXgAAAABTeW50aGV0aWNDYW1lcmEAU3ludGhldGljTW9kZWwAAAAEAAEAAgAAAAJOAAAAAAIABQAAAAMAAACUAAMAAgAAAAJFAAAAAAQABQAAAAMAAACsAAAAAAAAADIAAAABAAAADwAAAAEAAAABAAAAAQAAAHgAAAABAAAACgAAAAEAAAAUAAAAAf/bAEMACAYGBwYFCAcHBwkJCAoMFA0MCwsMGRITDxQdGh8eHRocHCAkLicgIiwjHBwoNyksMDE0NDQfJzk9ODI8LjM0Mv/bAEMBCQkJDAsMGA0NGDIhHCEyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMv/AABEIAAUAAwMBIgACEQEDEQH/xAAVAAEBAAAAAAAAAAAAAAAAAAAABf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/xAAVAQEBAAAAAAAAAAAAAAAAAAAEBv/EABQRAQAAAAAAAAAAAAAAAAAAAAD/2gAMAwEAAhEDEQA/AKQCYEf/2Q==";

    internal static async Task RunAsync(VaultService vault, string root)
    {
        byte[] original = Convert.FromBase64String(Fixture);
        string source = Path.Combine(root, "gps-test.jpg");
        string target = Path.Combine(root, PhotoExport.CopyName("gps-test.jpg"));
        await File.WriteAllBytesAsync(source, original);
        var item = await vault.ImportFileAsync(source, false);
        try
        {
            using (var input = vault.OpenDecryptedStream(item))
            {
                var metadata = await PhotoExport.InspectAsync(input, default);
                if (!metadata.Camera || !metadata.Location) throw new InvalidDataException("Camera/GPS fixture was not detected.");
            }

            await vault.ExportItemAsync(item, target, stripPhotoMetadata: true);
            byte[] png = await File.ReadAllBytesAsync(target);
            if (!png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16)) != 5 || BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20)) != 3)
                throw new InvalidDataException("PNG orientation was not preserved.");
            for (int offset = 8; offset < png.Length;)
            {
                int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(offset));
                var chunk = Encoding.ASCII.GetString(png, offset + 4, 4);
                if (chunk is "eXIf" or "tEXt" or "iTXt" or "zTXt")
                    throw new InvalidDataException("PNG contains private metadata.");
                offset = checked(offset + 12 + length);
            }
            bool staleRejected = false;
            try { await vault.ExportItemAsync(item, target, stripPhotoMetadata: true, expectedEpoch: vault.CollectionEpoch - 1); }
            catch (InvalidOperationException) { staleRejected = true; }
            if (!staleRejected || !File.ReadAllBytes(target).SequenceEqual(png))
                throw new InvalidDataException("An expired dialog was able to export the photo.");
            string originalExport = Path.Combine(root, "gps-original.jpg");
            await vault.ExportItemAsync(item, originalExport);
            if (!File.ReadAllBytes(source).SequenceEqual(original) || !File.ReadAllBytes(originalExport).SequenceEqual(original))
                throw new InvalidDataException("Original photo changed.");

            string? savedDigest = item.ContentSha256;
            item.ContentSha256 = new string('0', 64);
            try
            {
                foreach (bool strip in new[] { false, true })
                {
                    bool refused = false;
                    try { await vault.ExportItemAsync(item, target, stripPhotoMetadata: strip); }
                    catch (InvalidDataException) { refused = true; }
                    if (!refused || !File.ReadAllBytes(target).SequenceEqual(png) || Directory.EnumerateFiles(root, "*.part").Any())
                        throw new InvalidDataException("A conflicting content digest published an export.");
                }
            }
            finally { item.ContentSha256 = savedDigest; }

            string invalid = Path.Combine(root, "corrupt-photo.jpg");
            await File.WriteAllBytesAsync(invalid, [0x41, 0x42, 0x43]);
            var corrupt = await vault.ImportFileAsync(invalid, false);
            try
            {
                bool rejected = false;
                try { await vault.ExportItemAsync(corrupt, target, stripPhotoMetadata: true); }
                catch (Exception) { rejected = true; }
                if (!rejected || !File.ReadAllBytes(target).SequenceEqual(png) || Directory.EnumerateFiles(root, "*.part").Any())
                    throw new InvalidDataException("Failed conversion changed the destination or exposed a partial file.");
            }
            finally { await vault.DeleteItemAsync(corrupt); }
        }
        finally { await vault.DeleteItemAsync(item); }
    }
}
