using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BigBrother.Security;

namespace frontend.Services;

public static class ClientUpdateBundle
{
    private const int MaxMetadata = 4 * 128 * 1024;
    private const int MaxPackage = 1024 * 1024 * 1024;
    private const string InvalidBundle = "Файл .bbupdate повреждён или имеет неподдерживаемый формат.";

    private sealed record Package(ZipArchiveEntry Entry, string Digest)
    {
        public string Name => Entry.FullName;
    }

    public static JsonObject Import(string location, RSA key, Func<string, ReleaseChecksums>? fetch = null, string? privateDirectory = null)
    {
        try
        {
            using var input = File.OpenRead(location);
            CheckDirectory(input);
            using var archive = new ZipArchive(input, ZipArchiveMode.Read);
            if (archive.Entries.Count is not (3 or 6)) throw new IOException(InvalidBundle);
            byte[] metadata = ReadSmall(archive, "release.json", MaxMetadata);
            bool standalone = archive.Entries.Count == 3;
            byte[] signature = ReadSmall(archive, "release.sig", standalone ? 4096 : 1024);
            if (standalone)
                ReleaseSignature.VerifySignatures(key, metadata, Encoding.ASCII.GetString(signature));
            else if (key.KeySize < 3072 || signature.Length != key.KeySize / 8 ||
                !key.VerifyData(metadata, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                throw new IOException("Не удалось подтвердить подпись обновления. Проверьте источник файла и версию установщика сервера.");

            var options = new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 12 };
            if (JsonNode.Parse(metadata, documentOptions: options) is not JsonObject release ||
                release["publication_format"]?.GetValue<int>() != (standalone ? 3 : 2) ||
                !Version.TryParse(release["version"]?.GetValue<string>(), out var version) ||
                version.Revision != -1 || version.Build < 0 || version <= new Version(3, 0, 1) ||
                version.Major > 65534 || version.Minor > 65534 || version.Build > 65534)
                throw new IOException(InvalidBundle);

            string id = Convert.ToHexStringLower(SHA256.HashData(metadata).AsSpan(0, 12));
            string directory = Path.Combine(privateDirectory ?? Path.GetDirectoryName(location)!, "BB-" + id);
            Package ReadPackage(JsonNode? node, string expected, string kind)
            {
                string name = $"BigBrother-{expected}-Client-{kind}.exe";
                if (node is not JsonObject data || data["version"]?.GetValue<string>() != expected ||
                    data["file"]?.GetValue<string>() != name || !ValidFields(data, node == release) ||
                    data["sha256"]?.GetValue<string>() is not { Length: 64 } digest ||
                    data["size"]?.GetValue<long>() is not long size || size is < 2 or > MaxPackage)
                    throw new IOException(InvalidBundle);

                var entry = Find(archive, name);
                if (size != entry.Length) throw new IOException($"Размер файла {name} не совпадает с указанным в пакете.");
                try { ReleaseSignature.Verify(key, expected, name, size, digest, data["signature"]?.GetValue<string>()); }
                catch (IOException ex) { throw new IOException($"Не удалось подтвердить подпись файла {name}.", ex); }
                data["location"] = Path.Combine(directory, name);
                return new(entry, digest);
            }

            Package[] packages = standalone ? [ReadPackage(release, version.ToString(), "Update")] : [
                ReadPackage(release, version.ToString(), "Update"),
                ReadPackage(release["legacy_setup"], version.ToString(), "Setup"),
                ReadPackage(release["legacy_bridge"], "2.2.1", "Update"),
                ReadPackage(release["inventory_bridge"], "3.0.1", "Update"),
            ];
            if (packages.Select(p => p.Digest).Distinct().Count() != packages.Length)
                throw new IOException(InvalidBundle);
            if (fetch != null)
            {
                var sums = fetch(version.ToString());
                input.Position = 0;
                sums.Verify($"BigBrother-{version}-Client-Update.bbupdate", Convert.ToHexStringLower(SHA256.HashData(input)));
                foreach (var package in packages) sums.Verify(package.Name, package.Digest);
            }
            Stage(directory, packages);
            release["bundle_source"] = location;
            return release;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or CryptographicException
                                    or JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new IOException(InvalidBundle, ex);
        }
    }

    private static bool ValidFields(JsonObject data, bool primary)
    {
        if (data["publication_format"]?.GetValue<int>() is not (null or 0 or 2 or 3)) return false;
        return data.All(p => p.Key switch {
            "version" or "file" or "size" or "sha256" or "signature" or "release_notes" or "publication_format" => true,
            "legacy_setup" or "inventory_bridge" or "legacy_bridge" => primary && data["publication_format"]?.GetValue<int>() == 2,
            _ => false
        });
    }

    private static void CheckDirectory(Stream input)
    {
        // Bound the ZIP directory before ZipArchive allocates objects for untrusted entries.
        Span<byte> end = stackalloc byte[22];
        if (input.Length < end.Length || input.Length > int.MaxValue) throw new IOException(InvalidBundle);
        input.Seek(-end.Length, SeekOrigin.End);
        input.ReadExactly(end);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        if (!end[..4].SequenceEqual("PK\x05\x06"u8) || BinaryPrimitives.ReadUInt16LittleEndian(end[10..]) is not (3 or 6) ||
            length > 4096 || (long)offset + length != input.Length - end.Length ||
            BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != 0)
            throw new IOException(InvalidBundle);
        input.Position = 0;
    }

    private static ZipArchiveEntry Find(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name);
        if (entry == null || entry.IsEncrypted || entry.CompressedLength != entry.Length)
            throw new IOException(InvalidBundle);
        return entry;
    }

    private static byte[] ReadSmall(ZipArchive archive, string name, int limit)
    {
        var entry = Find(archive, name);
        if (entry.Length < 1 || entry.Length > limit) throw new IOException(InvalidBundle);
        var bytes = new byte[entry.Length];
        using var stream = entry.Open();
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException(InvalidBundle);
        return bytes;
    }

    private static void VerifyContents(Package package, Stream output)
    {
        using var input = package.Entry.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long remaining = package.Entry.Length;
        while (remaining > 0)
        {
            int count = (int)Math.Min(buffer.Length, remaining);
            input.ReadExactly(buffer, 0, count);
            hash.AppendData(buffer, 0, count);
            output.Write(buffer, 0, count);
            remaining -= count;
        }
        if (input.ReadByte() != -1 || Convert.ToHexStringLower(hash.GetHashAndReset()) != package.Digest)
            throw new IOException($"Содержимое файла {package.Name} не совпадает с подписанным обновлением.");
    }

    private static void Stage(string directory, Package[] packages)
    {
        if (Directory.Exists(directory))
        {
            foreach (var package in packages) VerifyContents(package, Stream.Null);
        }
        else
        {
            StageNew(directory, packages);
        }

        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Папка публикации не должна быть ссылкой.");
        foreach (var package in packages)
        {
            var file = new FileInfo(Path.Combine(directory, package.Name));
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length != package.Entry.Length)
                throw new IOException($"Не удалось проверить файл публикации {file.FullName}.");
            using var input = file.OpenRead();
            if (Convert.ToHexStringLower(SHA256.HashData(input)) != package.Digest)
                throw new IOException($"Файл публикации {file.FullName} повреждён. Выберите другую общую папку.");
        }
    }

    private static void StageNew(string directory, Package[] packages)
    {
        string temp = Path.Combine(Path.GetDirectoryName(directory)!, "BB-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var created = new List<string>();
        bool moved = false;
        try
        {
            foreach (var package in packages)
            {
                string path = Path.Combine(temp, package.Name);
                string partial = path + ".part";
                using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created.Add(partial);
                    VerifyContents(package, output);
                    output.Flush(true);
                }
                MoveWithRetry(() => File.Move(partial, path));
                created[^1] = path;
            }
            try
            {
                MoveWithRetry(() => Directory.Move(temp, directory));
                moved = true;
            }
            catch (IOException) when (Directory.Exists(directory))
            {
                // A concurrent publication won. Stage verifies its files before returning.
            }
        }
        finally
        {
            if (!moved && Directory.Exists(temp) && !File.GetAttributes(temp).HasFlag(FileAttributes.ReparsePoint))
            {
                foreach (string path in created) File.Delete(path);
                Directory.Delete(temp);
            }
        }
    }

    internal static void MoveWithRetry(Action move)
    {
        // Windows can briefly deny a rename while newly written executables are open.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                move();
                return;
            }
            catch (Exception ex) when (attempt < 4 && ex is IOException or UnauthorizedAccessException &&
                                       (ex.HResult & 0xffff) is 5 or 32 or 33)
            {
                System.Threading.Thread.Sleep(100 << attempt);
            }
        }
    }
}
