using System.Security.Cryptography;
using System.Text.Json.Nodes;
using frontend.Services;

internal static class ClientUpdatePublicationTests
{
    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory();
        string Package(string version, string kind, bool routed = false)
        {
            string name = $"BigBrother-{version}-Client-{kind}.exe";
            string path = Path.Combine(root.FullName, name);
            File.WriteAllText(path, name);
            var manifest = new JsonObject {
                ["file"] = name, ["version"] = version, ["size"] = new FileInfo(path).Length,
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))),
            };
            if (routed) manifest["publication_format"] = 2;
            File.WriteAllText(Path.ChangeExtension(path, ".manifest.json"), manifest.ToJsonString());
            return path;
        }

        static void ExpectFailure(string path)
        {
            try { ClientUpdatePublication.Read(path); }
            catch (IOException) { return; }
            throw new Exception($"Accepted incomplete or corrupt publication: {path}");
        }

        try
        {
            string legacy = Package("2.2.1", "Update");
            if (ClientUpdatePublication.Read(legacy).IsBundle) throw new Exception("Incorrect legacy format");
            string first = Package("3.0.1", "Update", true);
            string setup = Package("3.0.1", "Setup");
            string later = Package("4.1.0", "Update", true);
            string laterSetup = Package("4.1.0", "Setup");
            foreach (var (path, targetSetup) in new[] { (first, setup), (later, laterSetup) })
            {
                var publication = ClientUpdatePublication.Read(path);
                var metadata = JsonNode.Parse(publication.Metadata)!;
                if (!publication.IsBundle || metadata["location"]!.GetValue<string>() != path ||
                    metadata["legacy_bridge"]!["location"]!.GetValue<string>() != legacy ||
                    metadata["legacy_setup"]!["location"]!.GetValue<string>() != targetSetup ||
                    metadata["inventory_bridge"]!["location"]!.GetValue<string>() != first ||
                    metadata["inventory_bridge"]!["legacy_bridge"] != null)
                    throw new Exception("Publication lost a migration route or nested unrelated packages");
            }

            ExpectFailure(setup);
            foreach (string path in new[] { first, laterSetup, legacy, later })
            {
                byte[] saved = File.ReadAllBytes(path);
                File.WriteAllBytes(path, new byte[saved.Length]);
                ExpectFailure(later);
                File.WriteAllBytes(path, saved);
                string manifest = Path.ChangeExtension(path, ".manifest.json");
                File.Move(manifest, manifest + ".saved");
                ExpectFailure(later);
                File.Move(manifest + ".saved", manifest);
            }
            Console.WriteLine("PASS: release publications verify every migration artifact before submission.");
        }
        finally { root.Delete(true); }
    }
}
