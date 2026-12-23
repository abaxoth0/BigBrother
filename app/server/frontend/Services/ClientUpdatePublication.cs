using System.IO;
using BigBrother.Security;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace frontend.Services;

internal sealed record ClientUpdatePublication(string Metadata, bool IsBundle)
{
    public const string FileFilter = "Обновление BigBrother (*.bbupdate)|*.bbupdate|Подписанный пакет старого формата (*.exe)|*.exe";

    public static bool Supports(string path) =>
        path.EndsWith(".bbupdate", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    public static ClientUpdatePublication Read(string location)
    {
        using var key = ReleaseSignature.OpenTrustedKey();
        return Read(location, key, ReleaseChecksums.Enabled(server: true)
            ? version => ReleaseChecksums.FetchAsync(version).GetAwaiter().GetResult() : null);
    }

    internal static ClientUpdatePublication Read(string location, RSA key, Func<string, ReleaseChecksums>? fetch = null)
    {
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        if (location.EndsWith(".bbupdate", StringComparison.OrdinalIgnoreCase))
            return new(ClientUpdateBundle.Import(location, key, fetch).ToJsonString(options), true);

        var primary = ReadVerified(location, key);
        bool bundle = primary.ContainsKey("publication_format");
        if (bundle)
        {
            var version = primary["version"]?.GetValue<string>() ?? "";
            if (primary["publication_format"]?.GetValue<int>() != 2 ||
                !Regex.IsMatch(version, @"\A[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z") ||
                !string.Equals(Path.GetFileName(location), $"BigBrother-{version}-Client-Update.exe", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Выберите пакет Client-Update с исходным именем из каталога сборки.");

            var directory = Path.GetDirectoryName(location)!;
            var inventoryBridge = version == "3.0.1"
                ? primary.DeepClone()
                : ReadVerified(Path.Combine(directory, "BigBrother-3.0.1-Client-Update.exe"), key);
            primary["legacy_bridge"] = ReadVerified(Path.Combine(directory, "BigBrother-2.2.1-Client-Update.exe"), key);
            primary["legacy_setup"] = ReadVerified(Path.Combine(directory, $"BigBrother-{version}-Client-Setup.exe"), key);
            primary["inventory_bridge"] = inventoryBridge;
        }
        else if (Path.GetFileName(location).EndsWith("-Client-Setup.exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("Выберите Client-Update. Установщик Client-Setup будет проверен вместе с ним.");
        }

        if (fetch != null)
        {
            var sums = fetch(primary["version"]!.GetValue<string>());
            foreach (var data in new[] { primary, primary["legacy_bridge"], primary["inventory_bridge"], primary["legacy_setup"] })
                if (data != null) sums.Verify(data["file"]!.GetValue<string>(), data["sha256"]!.GetValue<string>());
        }
        return new(primary.ToJsonString(options), bundle);
    }

    private static JsonObject ReadVerified(string path, RSA key)
    {
        var manifest = new FileInfo(Path.ChangeExtension(path, ".manifest.json"));
        if (!manifest.Exists || manifest.Length >= 128 * 1024)
            throw new IOException($"Манифест отсутствует или слишком велик: {manifest.Name}");
        if (JsonNode.Parse(File.ReadAllText(manifest.FullName)) is not JsonObject data ||
            data.ContainsKey("legacy_bridge") || data.ContainsKey("legacy_setup") || data.ContainsKey("inventory_bridge") ||
            data.ContainsKey("bundle_source"))
            throw new IOException($"Некорректный манифест: {manifest.Name}");
        using var package = File.OpenRead(path);
        if (package.Length != data["size"]?.GetValue<long>() ||
            Convert.ToHexStringLower(SHA256.HashData(package)) != data["sha256"]?.GetValue<string>())
            throw new IOException($"Размер или SHA-256 пакета не совпадает с манифестом: {Path.GetFileName(path)}");
        var sidecar = new FileInfo(path + ".sig");
        if (!sidecar.Exists || sidecar.Length > 2048)
            throw new IOException($"Missing or invalid release signature: {sidecar.Name}");
        var signature = File.ReadAllText(sidecar.FullName).Trim();
        if (data["file"]?.GetValue<string>() != Path.GetFileName(path))
            throw new IOException("Release filename differs from its manifest.");
        ReleaseSignature.Verify(key, data["version"]!.GetValue<string>(), Path.GetFileName(path),
            package.Length, data["sha256"]!.GetValue<string>(), signature);
        data["signature"] = signature;
        data["location"] = path;
        return data;
    }
}
