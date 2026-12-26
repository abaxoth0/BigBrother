using frontend.Services;

internal static class UpdatePayloadTests
{
    private const string Version = "4.0.0";
    private const string Monitor = "BigBrother Process Monitor.exe";
    private const string Helper = "apps/Reports/Report Helper.exe";

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (IOException error)
        {
            Assert(error.Message.Contains(message, StringComparison.OrdinalIgnoreCase), error.Message);
            return;
        }
        throw new Exception("Update unexpectedly accepted: " + message);
    }

    private static void Write(string root, string name, string value)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
    }

    private static void MakePayload(string root, string[] files, bool inventory = true)
    {
        foreach (var name in files) Write(root, name, name == "client-version.txt" ? Version : "package: " + name);
        if (inventory)
            File.WriteAllLines(Path.Combine(root, UpdatePayload.InventoryName),
                files.Select(name => UpdateSnapshot.Hash(Path.Combine(root, name)) + "\t" + name));
    }

    internal static void Run(string root)
    {
        Directory.CreateDirectory(root);
        var modern = Path.Combine(root, "modern");
        var names = UpdatePayload.LegacyFiles.Concat([Helper, "themes.json", "locales/ru/report.json",
            "BigBrother Web Proxy.exe", UpdateServiceState.FirewallWorker, UpdateServiceState.ProxyWorker]).ToArray();
        var manifest = Path.Combine(modern, UpdatePayload.InventoryName);
        MakePayload(modern, names);

        // The base production inventory is deliberately frozen at the last pre-inventory layout.
        Assert(UpdatePayload.LegacyFiles.Length == 13 && UpdatePayload.LegacyFiles.Contains(Monitor),
            "The unversioned extraction contract changed.");
        var legacy = Path.Combine(root, "legacy");
        MakePayload(legacy, UpdatePayload.LegacyFiles, false);
        var initialInstall = UpdatePayload.Read(legacy, Version);
        var initial = Path.Combine(root, "initial");
        Directory.CreateDirectory(initial);
        initialInstall.Install(initial, new UpdateSnapshot());
        Assert(File.Exists(Path.Combine(initial, Monitor)), "Missing legacy monitor after apply.");

        foreach (bool originalFile in new[] { true, false })
        {
            var change = Path.Combine(root, originalFile ? "file-to-dir" : "dir-to-file");
            var installed = Path.Combine(change, "installed");
            var incoming = Path.Combine(change, "incoming");
            var backupPath = Path.Combine(change, "backup");
            string oldName = originalFile ? "assets/icon" : "assets/icon/default.bin";
            string newName = originalFile ? "assets/icon/default.bin" : "assets/icon";
            MakePayload(installed, [.. UpdatePayload.LegacyFiles, oldName]);
            MakePayload(incoming, [.. UpdatePayload.LegacyFiles, newName]);
            Write(installed, "assets/unmanaged", "retain");
            var prior = UpdateSnapshot.Capture(installed, backupPath, (_, _) => "");
            var next = UpdatePayload.Read(incoming, Version);
            Reject(() => next.ValidateDestination(installed), "replace");
            Reject(() => next.Install(installed, prior), "replace");
            Assert(File.ReadAllText(Path.Combine(installed, oldName)) == "package: " + oldName,
                "Preflight changed the installed file.");

            // Recover an interrupted layout change made by a previously shipped updater.
            File.Delete(Path.Combine(installed, oldName));
            if (!originalFile) Directory.Delete(Path.Combine(installed, "assets/icon"));
            Write(installed, newName, "replacement");
            for (int attempt = 0; attempt < 2; attempt++)
                prior.Restore(installed, backupPath, (_, _, _) => {});
            Assert(File.ReadAllText(Path.Combine(installed, oldName)) == "package: " + oldName &&
                File.ReadAllText(Path.Combine(installed, "assets/unmanaged")) == "retain",
                "Recovery did not restore the original path kind and its sibling.");
        }

        var cleanManifest = File.ReadAllText(manifest);
        Write(modern, "extra.dll", "extra");
        Reject(() => UpdatePayload.Read(modern, Version), "Unexpected file");
        File.Delete(Path.Combine(modern, "extra.dll"));
        File.Delete(Path.Combine(modern, Helper));
        Reject(() => UpdatePayload.Read(modern, Version), Helper);
        Write(modern, Helper, "damaged");
        Reject(() => UpdatePayload.Read(modern, Version), "SHA-256");
        Write(modern, Helper, "package: " + Helper);
        Reject(() => UpdatePayload.Read(modern, "4.0.1"), "version mismatch");

        foreach (var badName in new[] {
            "../other.exe", "GUI/../client_sigkey.key", "GUI//empty.dll", "/outside.dll", "D:/outside.dll",
            @"GUI\alias.dll", "file.dll:alternate", "file.dll.", "file.dll ", "GUI/COM1.dat",
            "client_sigkey.key", "whitelist.txt", "config/settings.exe", "logs/modified.dll", "unins000.exe",
            "GUI/PROGRA~1/config.ini", "DATA/client.json", "temp/change.txt", "LOGS/saved.txt", "whitelist.txt/a",
            "snapshot.json", "transaction.json.new", "a/file.bbupdate-0123456789", "COn .cfg", "LPT¹.setup",
            "config./unsafe", "config /path", "unins000.exe/alias", UpdatePayload.InventoryName
        })
        {
            File.WriteAllText(manifest, cleanManifest + new string('0', 64) + "\t" + badName);
            Reject(() => UpdatePayload.Read(modern, Version), "Invalid or duplicate");
        }
        File.WriteAllText(manifest, cleanManifest + new string('f', 64) + "\t" + Monitor.ToUpperInvariant());
        Reject(() => UpdatePayload.Read(modern, Version), "duplicate");
        File.WriteAllText(manifest, "invalid hash\tBigBrother Client Daemon.exe");
        Reject(() => UpdatePayload.Read(modern, Version), "Invalid");
        File.WriteAllLines(manifest, File.ReadAllLines(Path.Combine(legacy, UpdatePayload.InventoryName))
            .Where(line => !line.EndsWith("\tclient-version.txt")));
        Reject(() => UpdatePayload.Read(modern, Version), "required client component");
        File.WriteAllText(manifest, cleanManifest);
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(Path.Combine(modern, "junction"), initial);
            Reject(() => UpdatePayload.Read(modern, Version), "link");
            Directory.Delete(Path.Combine(modern, "junction"));
        }

        var data = Path.Combine(initial, "config", "config.ini");
        Write(initial, "config/config.ini", "credentials");
        Write(initial, "GUI/user-file.txt", "user data");
        var backup = Path.Combine(root, "backup");
        var snapshot = UpdateSnapshot.Capture(initial, backup, (_, _) => "");
        var upgrade = UpdatePayload.Read(modern, Version);
        UpdateServiceState.RequireWorkers(upgrade.NamesInPackage);
        upgrade.RecordAddedPaths(snapshot);
        upgrade.Install(initial, snapshot);
        UpdateServiceState.RequireWorkers(UpdatePayload.InstalledFiles(initial).Keys);
        Assert(File.Exists(Path.Combine(initial, Helper)), "New component missing after direct upgrade.");
        Assert(File.ReadAllText(data) == "credentials", "User configuration changed.");
        Write(initial, "locales/new-user-data", "new user data");
        Write(initial, Helper + ".bbupdate-0123456789abcdef0123456789abcdef", "partial temporary");
        snapshot.Restore(initial, backup, (_, _, _) => {});
        Assert(File.ReadAllText(Path.Combine(initial, "locales/new-user-data")) == "new user data",
            "Rollback deleted an unrelated file created since the snapshot.");
        File.Delete(Path.Combine(initial, "locales/new-user-data"));
        Directory.Delete(Path.Combine(initial, "locales"));
        Assert(!File.Exists(Path.Combine(initial, Helper)) && !Directory.Exists(Path.Combine(initial, "apps")),
            "Rollback left a new component installed.");
        Assert(File.Exists(Path.Combine(initial, Monitor)), "Rollback lost an original component.");
        Assert(!File.Exists(Path.Combine(initial, UpdateServiceState.FirewallWorker)) &&
            !File.Exists(Path.Combine(initial, UpdateServiceState.ProxyWorker)) &&
            !UpdatePayload.InstalledFiles(initial).ContainsKey(UpdateServiceState.FirewallWorker),
            "Rollback did not restore the prior service layout.");

        var reduced = Path.Combine(root, "reduced");
        MakePayload(reduced, names.Where(name => name != Monitor).Reverse().ToArray());
        var nextUpgrade = UpdatePayload.Read(reduced, Version);
        nextUpgrade.RecordAddedPaths(snapshot);
        nextUpgrade.Install(initial, snapshot);
        Assert(!File.Exists(Path.Combine(initial, Monitor)) && File.Exists(Path.Combine(initial, Helper)),
            "Added and retired components did not match the release inventory.");
        Assert(File.ReadAllText(Path.Combine(initial, "GUI/user-file.txt")) == "user data",
            "Unmanaged GUI file was removed.");
        snapshot.Restore(initial, backup, (_, _, _) => {});
        Assert(File.ReadAllText(Path.Combine(initial, Monitor)) == "package: " + Monitor, "Retired component lost on rollback.");

        Reject(() => nextUpgrade.Install(initial, snapshot, prepare: (temporary, _) =>
        {
            if (Path.GetFileName(temporary).StartsWith(UpdatePayload.InventoryName + ".bbupdate-"))
                throw new IOException("interrupted apply");
        }), "interrupted apply");
        Assert(!File.Exists(Path.Combine(initial, Monitor)) && File.Exists(Path.Combine(initial, Helper)),
            "The interrupted install did not exercise a partial layout change.");
        snapshot.Restore(initial, backup, (_, _, _) => {});
        Assert(File.Exists(Path.Combine(initial, Monitor)) && !Directory.Exists(Path.Combine(initial, "locales")) &&
            !File.Exists(Path.Combine(initial, "themes.json")), "Partial upgrade rollback left the new layout installed.");
        Assert(File.ReadAllText(data) == "credentials", "Partial upgrade rollback changed user configuration.");

        File.Delete(Path.Combine(initial, UpdatePayload.InventoryName));
        var noInventory = UpdateSnapshot.Capture(initial, Path.Combine(root, "before-first-inventory"), (_, _) => "");
        nextUpgrade.Install(initial, noInventory);
        Assert(File.Exists(Path.Combine(initial, Monitor)), "Retired a file without a prior ownership hash.");
        snapshot.Restore(initial, backup, (_, _, _) => {});

        Write(initial, Monitor, "locally modified component");
        var changed = UpdateSnapshot.Capture(initial, Path.Combine(root, "changed-backup"), (_, _) => "");
        nextUpgrade.Install(initial, changed);
        Assert(File.ReadAllText(Path.Combine(initial, Monitor)) == "locally modified component",
            "Retirement deleted a locally modified file.");

        Write(initial, "apps/extra.dll", "existing unrelated file");
        var occupied = UpdateSnapshot.Capture(initial, Path.Combine(root, "occupied-backup"), (_, _) => "");
        var collision = Path.Combine(root, "collision");
        MakePayload(collision, names.Append("apps/extra.dll").ToArray());
        Reject(() => UpdatePayload.Read(collision, Version).Install(initial, occupied), "unmanaged");
        Assert(File.ReadAllText(Path.Combine(initial, "apps/extra.dll")) == "existing unrelated file",
            "An existing unmanaged file was overwritten.");

        File.Delete(Path.Combine(legacy, UpdatePayload.InventoryName));
        File.Delete(Path.Combine(legacy, Monitor));
        Reject(() => UpdatePayload.Read(legacy, Version), Monitor);
        Write(legacy, Monitor, "package: " + Monitor);
        Write(legacy, Helper, "extra");
        Reject(() => UpdatePayload.Read(legacy, Version), "Unexpected file");
        Console.WriteLine("PASS: legacy and versioned package validation, added and retired components, rollback and user state.");
    }
}
