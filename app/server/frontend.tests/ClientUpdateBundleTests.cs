using BigBrother.Security;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using frontend.Services;

internal static class ClientUpdateBundleTests
{
    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            TestRenameRetry();
            RunFixture(root.FullName);
            RunBuiltRelease(root.FullName);
        }
        finally { root.Delete(true); }
    }

    private static void TestRenameRetry()
    {
        int attempts = 0;
        ClientUpdateBundle.MoveWithRetry(() =>
        {
            attempts++;
            if (attempts == 1) throw new IOException("Access denied", unchecked((int)0x80070005));
            if (attempts == 2) throw new IOException("Sharing violation", unchecked((int)0x80070020));
        });
        if (attempts != 3) throw new Exception("Temporary rename failure was not retried.");

        attempts = 0;
        try
        {
            ClientUpdateBundle.MoveWithRetry(() =>
            {
                attempts++;
                throw new UnauthorizedAccessException();
            });
            throw new Exception("Permanent rename failure was lost.");
        }
        catch (UnauthorizedAccessException) when (attempts == 5) { }
    }

    private static void RunFixture(string folder)
    {
        using var key = RSA.Create(3072);
        string path = Path.Combine(folder, "Обновление.BBUPDATE");
        if (!ClientUpdatePublication.Supports(path) || !ClientUpdatePublication.Supports("package.exe") ||
            ClientUpdatePublication.Supports("package.bbupdate.txt"))
            throw new Exception("Unexpected update picker filter");

        var files = new Dictionary<string, byte[]>();
        JsonObject Manifest(string version, string kind = "Update")
        {
            string name = $"BigBrother-{version}-Client-{kind}.exe";
            var body = files[name] = Encoding.UTF8.GetBytes(name);
            string hash = Convert.ToHexStringLower(SHA256.HashData(body));
            string message = $"BigBrother release v1\n{version}\n{name}\n{body.Length}\n{hash}\n";
            return new JsonObject {
                ["version"] = version, ["file"] = name, ["sha256"] = hash, ["size"] = body.Length,
                ["signature"] = Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(message),
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            };
        }

        var release = Manifest("4.1.0");
        release["publication_format"] = 2;
        release["legacy_bridge"] = Manifest("2.2.1");
        release["legacy_setup"] = Manifest("4.1.0", "Setup");
        release["inventory_bridge"] = Manifest("3.0.1");
        release["release_notes"] = JsonNode.Parse("""{"version":"4.1.0","sections":[{"kind":"fixed","items":["Исправление"]}]}""");
        void Pack(Action<JsonObject>? edit = null, string? replaceLast = null, bool corruptPayload = false,
                  bool corruptMetadata = false)
        {
            using var file = File.Create(path);
            using var archive = new ZipArchive(file, ZipArchiveMode.Create);
            void Write(string name, byte[] data)
            {
                using var stream = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
                stream.Write(data);
            }
            var manifest = release.DeepClone().AsObject();
            edit?.Invoke(manifest);
            byte[] data = Encoding.UTF8.GetBytes(manifest.ToJsonString());
            byte[] signature = key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            Write("release.sig", files.Count == 1 ? Encoding.ASCII.GetBytes(Convert.ToBase64String(signature)) : signature);
            if (corruptMetadata) data = [..data, 32];
            Write("release.json", data);
            foreach (var (name, body) in files)
            {
                if (name != "BigBrother-3.0.1-Client-Update.exe") Write(name, body);
                else Write(replaceLast ?? name, corruptPayload ? new byte[body.Length] : body);
            }
        }

        void Reject(RSA? trusted = null)
        {
            try { ClientUpdatePublication.Read(path, trusted ?? key); }
            catch (IOException) { return; }
            throw new Exception("Accepted invalid update bundle");
        }

        Pack();
        using (var wrong = RSA.Create(3072)) Reject(wrong);
        Pack(corruptMetadata: true);
        Reject();
        Pack(corruptPayload: true);
        Reject();
        Pack(replaceLast: "../escape.exe");
        Reject();
        Pack(replaceLast: "release.sig");
        Reject();
        Pack(obj => obj["legacy_setup"]!["signature"] = obj["signature"]!.GetValue<string>());
        Reject();
        Pack(obj => obj["legacy_setup"]!["file"] = "../escape.exe");
        Reject();
        Pack(obj => obj["inventory_bridge"]!["legacy_setup"] = new JsonObject());
        Reject();
        Pack(obj => obj["legacy_bridge"]!["publication_format"] = 8);
        Reject();
        Pack(obj => obj["location"] = "external.exe");
        Reject();
        Pack(obj => obj["legacy_bridge"]!["size"] = 1024L * 1024 * 1024 + 1);
        Reject();
        File.WriteAllText(path, "incomplete");
        Reject();
        if (Directory.EnumerateFileSystemEntries(folder).Count() != 1)
            throw new Exception("An invalid bundle left a partial publication");

        Pack();
        var sha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        var sums = sha + "  BigBrother-4.1.0-Client-Update.bbupdate\n" +
            string.Concat(files.Select(entry => Convert.ToHexStringLower(SHA256.HashData(entry.Value)) + "  " + entry.Key + "\n"));
        foreach (var bad in new[] { sums.Replace(sha, new string('0', 64)), sums.Replace("2.2.1", "2.2.0") })
        {
            try
            {
                ClientUpdatePublication.Read(path, key, _ => new ReleaseChecksums(bad));
                throw new Exception("Published a release with invalid GitHub checksums.");
            }
            catch (IOException) { }
            if (Directory.EnumerateDirectories(folder).Any()) throw new Exception("Staged before checksum validation.");
        }
        ClientUpdatePublication.Read(path, key, v => v == "4.1.0" ? new ReleaseChecksums(sums) : throw new Exception(v));
        string published = VerifyPublication(path, key, files);
        var primary = new FileInfo(published);
        var before = primary.LastWriteTimeUtc;
        using (File.OpenRead(published))
        {
            if (VerifyPublication(path, key, files) != published || new FileInfo(published).LastWriteTimeUtc != before)
                throw new Exception("A verified publication was not reused");
        }
        Pack(corruptPayload: true);
        Reject();
        Pack();
        File.WriteAllBytes(published, new byte[primary.Length]);
        Reject();
        if (File.ReadAllBytes(published).Any(b => b != 0))
            throw new Exception("A damaged cached package was overwritten");
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(published);
            File.WriteAllBytes(path + ".target", files[primary.Name]);
            File.CreateSymbolicLink(published, path + ".target");
            Reject();
        }
        files.Clear();
        release = Manifest("5.0.0");
        release["publication_format"] = 3;
        Pack(edit: data => data["legacy_bridge"] = new JsonObject());
        Reject();
        Pack(corruptMetadata: true);
        Reject();
        Pack();
        VerifyPublication(path, key, files);
        files[files.Keys.Single()][0] ^= 1;
        Pack();
        Reject();
        Console.WriteLine("PASS: signed single-file publication, migration routes, cache reuse, tampering and cleanup.");
    }

    private static string VerifyPublication(string path, RSA key, Dictionary<string, byte[]>? files = null)
    {
        var publication = ClientUpdatePublication.Read(path, key);
        var data = JsonNode.Parse(publication.Metadata)!;
        if (!publication.IsBundle || data["bundle_source"]!.GetValue<string>() != path)
            throw new Exception("Lost the selected bundle location");
        var primary = data["location"]!.GetValue<string>();
        var directory = Path.GetDirectoryName(primary)!;
        JsonNode[] packages = data["publication_format"]!.GetValue<int>() == 3
            ? [data] : [data, data["legacy_setup"]!, data["legacy_bridge"]!, data["inventory_bridge"]!];
        if (Path.GetDirectoryName(directory) != Path.GetDirectoryName(path) ||
            Directory.EnumerateFileSystemEntries(directory).Count() != packages.Length)
            throw new Exception("Unexpected number of staged files");
        foreach (var package in packages)
        {
            var name = package["file"]!.GetValue<string>();
            var location = package["location"]!.GetValue<string>();
            using var file = File.OpenRead(location);
            if (location != Path.Combine(directory, name) ||
                Convert.ToHexStringLower(SHA256.HashData(file)) != package["sha256"]!.GetValue<string>() ||
                (files != null && !File.ReadAllBytes(location).SequenceEqual(files[name])))
                throw new Exception("Wrong package file or hash for " + name);
        }
        return primary;
    }

    private static void RunBuiltRelease(string folder)
    {
        string? bundle = Environment.GetEnvironmentVariable("BB_TEST_BUNDLE");
        string? pem = Environment.GetEnvironmentVariable("BB_TEST_PUBLIC_KEY");
        if (bundle == null && pem == null) return;
        if (string.IsNullOrWhiteSpace(bundle) || string.IsNullOrWhiteSpace(pem))
            throw new Exception("Set BB_TEST_BUNDLE and BB_TEST_PUBLIC_KEY together");
        using var key = RSA.Create();
        key.ImportFromPem(File.ReadAllText(pem));
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "built")).FullName, "test.bbupdate");
        File.Copy(bundle, path);
        string sums = File.ReadAllText(Path.Combine(Path.GetDirectoryName(bundle)!, "SHA256SUMS"));
        ClientUpdatePublication.Read(path, key, _ => new ReleaseChecksums(sums));
        VerifyPublication(path, key);
        Console.WriteLine("PASS: build-generated bundle and release key verified.");
    }
}
