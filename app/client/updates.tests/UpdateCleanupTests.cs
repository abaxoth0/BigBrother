using frontend.Services;
using System.Text.Json;

internal static class UpdateCleanupTests
{
    internal static void Run(string root)
    {
        string install = Path.Combine(root, "client");
        foreach (string phase in new[] { "downloaded", "backing-up", "applying", "restoring", "awaiting-reboot",
                     "legacy-backup", "legacy-setup", "unknown", "failed", "restored", "complete" })
        {
            string work = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
            byte[] record = JsonSerializer.SerializeToUtf8Bytes(new { Install = install, Phase = phase, Update = new { version = "3.0.10" } });
            File.WriteAllBytes(Path.Combine(work, "transaction.json"), record);
            File.WriteAllText(Path.Combine(work, "extract.log"), "diagnostics");
            File.WriteAllText(Path.Combine(work, "package.exe"), "package");
            foreach (string name in new[] { "runner", "temp", "payload", "backup" })
                File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(work, name)).FullName, "file"), "data");
            UpdateCleanup.Reclaim(work, install + "-other", record);
            if (Directory.GetFileSystemEntries(work).Length != 7) throw new Exception("Cleaned another installation");
            UpdateCleanup.Reclaim(work, install, record);
            UpdateCleanup.Reclaim(work, install, record);
            int expected = phase switch { "complete" or "restored" => 2, "failed" => 3, _ => 7 };
            if (Directory.GetFileSystemEntries(work).Length != expected ||
                !File.Exists(Path.Combine(work, "transaction.json")) || !File.Exists(Path.Combine(work, "extract.log")) ||
                (phase == "failed" && !Directory.Exists(Path.Combine(work, "backup"))))
                throw new Exception($"Unexpected cleanup of {phase}");
        }
        var guarded = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        string package = Path.Combine(guarded, "package.exe");
        File.WriteAllText(package, "keep");
        foreach (var record in new object[]
        {
            new { Install = install, Phase = "complete" },
            new { Install = install, Phase = "failed", Update = new { version = "3.0.10" }, Snapshot = new { } },
            new { Install = install, Phase = "restored", Update = new { version = "unknown" } }
        })
        {
            UpdateCleanup.Reclaim(guarded, install, JsonSerializer.SerializeToUtf8Bytes(record));
            if (!File.Exists(package)) throw new Exception("Unrecognized or incomplete transaction was reclaimed");
        }

        if (!OperatingSystem.IsWindows())
        {
            var payload = Directory.CreateDirectory(Path.Combine(guarded, "payload"));
            var target = Directory.CreateDirectory(Path.Combine(root, "unrelated"));
            File.WriteAllText(Path.Combine(target.FullName, "important"), "keep");
            Directory.CreateSymbolicLink(Path.Combine(payload.FullName, "link"), target.FullName);
            UpdateCleanup.Reclaim(guarded, install, JsonSerializer.SerializeToUtf8Bytes(
                new { Install = install, Phase = "complete", Update = new { version = "3.0.10" } }));
            if (!File.Exists(Path.Combine(payload.FullName, "link", "important")))
                throw new Exception("Cleanup traversed or removed a linked directory");
        }
        Console.WriteLine("PASS: reclaim only terminal staging data, preserve recovery and diagnostics");
    }
}
