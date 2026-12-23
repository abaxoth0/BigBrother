using System.IO;
using System.Text.Json;

namespace frontend.Services;

internal static class UpdateCleanup
{
    internal static void Reclaim(string work, string install, byte[] journal)
    {
        if (!Guid.TryParseExact(Path.GetFileName(work), "N", out _)) return;
        using var document = JsonDocument.Parse(journal);
        var data = document.RootElement;
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("Install", out var target) || target.ValueKind != JsonValueKind.String ||
            !string.Equals(target.GetString(), install, StringComparison.OrdinalIgnoreCase) ||
            !data.TryGetProperty("Update", out var update) || update.ValueKind != JsonValueKind.Object ||
            !update.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String ||
            !Version.TryParse(version.GetString(), out _) ||
            !data.TryGetProperty("Phase", out var phase) || phase.ValueKind != JsonValueKind.String ||
            phase.GetString() is not ("complete" or "restored" or "failed")) return;

        // Old failed attempts can have an incomplete rollback. Keep their backups.
        bool failed = phase.GetString() == "failed";
        if (failed && data.TryGetProperty("Snapshot", out var snapshot) && snapshot.ValueKind != JsonValueKind.Null) return;

        UpdateSnapshot.RejectLinks(work);
        foreach (string name in new[] { "package.exe", "temp", "payload", "backup", "runner" })
        {
            if (failed && name == "backup") continue;
            var path = UpdateSnapshot.SafePath(work, name);
            if (name == "package.exe") File.Delete(path);
            else if (Directory.Exists(path) && !ContainsLink(path)) Directory.Delete(path, recursive: true);
        }
    }

    private static bool ContainsLink(string path)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                ((attributes & FileAttributes.Directory) != 0 && ContainsLink(entry))) return true;
        }
        return false;
    }
}
