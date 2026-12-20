using frontend.Services;
using System.Text;
using System.Text.Json;

internal static class UpdatePlanTests
{
    private static void Check(bool value)
    {
        if (!value) throw new Exception("Update plan assertion failed.");
    }

    private static void Reject(Action test)
    {
        try { test(); }
        catch (Exception ex) when (ex is IOException or JsonException) { return; }
        throw new Exception("Expected the updater to reject this operation.");
    }

    private sealed class Services : ICompanionManager
    {
        public readonly Dictionary<string, CompanionService> State = new(UpdatePlan.Names);
        public CompanionService? Inspect(string id) => State.GetValueOrDefault(id);
        public void Register(string id, bool automatic) => State.Add(id, new(id, automatic, false));
        public void Remove(string id)
        {
            Check(!State[id].Running);
            State.Remove(id);
        }
        public void Stop(string id) => State[id] = State[id] with { Running = false };
        public void Start(string id)
        {
            if (id == "Failed") throw new IOException("Failed health check.");
            State[id] = State[id] with { Running = true };
        }
    }

    internal static void Run(string root)
    {
        var folder = Path.Combine(root, "components");
        Directory.CreateDirectory(folder);
        var planFile = Path.Combine(folder, UpdatePlan.Name);
        var images = new Dictionary<string, string>(UpdatePlan.Names);
        UpdatePlan Read(string json)
        {
            File.WriteAllText(planFile, json);
            images[UpdatePlan.Name] = UpdateSnapshot.Hash(planFile);
            return UpdatePlan.Read(folder, images);
        }
        Check(UpdatePlan.Read(folder, images) == UpdatePlan.Empty);
        const string valid = """{"format":1,"services":["Report"],"migrations":[]}""";
        Reject(() => Read(valid));
        var binary = Path.Combine(folder, UpdatePlan.Image("Report"));
        Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
        File.WriteAllText(binary, "fixture");
        images[UpdatePlan.Image("Report")] = UpdateSnapshot.Hash(binary);
        var plan = Read(valid);
        var optional = Read(valid.Replace("\"services\"", "\"optionalServices\":[\"Report\"],\"services\""));
        Reject(() => Read(valid.Replace("\"services\"", "\"optionalServices\":[\"Unknown\"],\"services\"")));
        Reject(() => Read(valid.Replace("Report", "../Other")));
        Reject(() => Read(valid.Replace("Report", """Report","REPORT""")));
        Reject(() => Read(valid.Replace("\"format\":1", "\"format\":1,\"format\":1")));
        Reject(() => Read(valid.Replace("\"format\":1", "\"format\":1,\"command\":\"unknown\"")));
        File.WriteAllText(binary, "changed");
        Reject(() => Read(valid));

        var services = new Services();
        Reject(() => ServiceChanges.Configure(services, plan, "Report", null));
        Reject(() => ServiceChanges.Configure(services, optional, "Unknown", true));
        Check(ServiceChanges.Capture(services, UpdatePlan.Empty, optional).After.Length == 0);
        ServiceChanges.Configure(services, optional, "Report", true).Apply(services);
        Check(services.State["Report"] == new CompanionService("Report", true, true));
        ServiceChanges.Configure(services, optional, "Report", false).Apply(services);
        Check(ServiceChanges.Capture(services, optional, optional).After.Single() == new CompanionService("Report", false, false));
        ServiceChanges.Configure(services, optional, "Report", null).Apply(services);
        Check(services.State.Count == 0);
        Reject(() => ServiceChanges.Configure(services, plan with { Services = ["Failed"] }, "Failed", true).Apply(services));
        Check(services.State.Count == 0);
        services.State.Add("Old", new("Old", true, true));
        services.State.Add("Paused", new("Paused", false, false));
        var old = plan with { Services = ["Old", "Paused"] };
        var next = plan with { Services = ["Report", "Paused"] };
        Reject(() => ServiceChanges.Capture(services, UpdatePlan.Empty, old));
        var change = ServiceChanges.Capture(services, old, next);
        change.Stop(services, false);
        change.Reconcile(services, false);
        Check(!services.State.ContainsKey("Old") && services.State["Report"].Running && !services.State["Paused"].Running);
        var restored = JsonSerializer.Deserialize<ServiceChanges>(JsonSerializer.Serialize(change))!;
        restored.Stop(services, true);
        restored.Reconcile(services, true);
        Check(!services.State.ContainsKey("Report") && services.State["Old"].Running && !services.State["Paused"].Automatic);
        var failed = ServiceChanges.Capture(services, old, next with { Services = ["Failed"] });
        failed.Stop(services, false);
        Reject(() => failed.Reconcile(services, false));
        failed.Stop(services, true);
        failed.Reconcile(services, true);
        failed.Reconcile(services, true);
        Check(services.State.Count == 2 && services.State["Old"].Running);

        var ini = Path.Combine(folder, "config", "config.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(ini)!);
        const string original = "[prefs]\r\nold=yes\r\nobsolete=1\r\n; \u00fc\r\n[server]\r\ntoken=unchanged";
        File.WriteAllBytes(ini, Encoding.Latin1.GetBytes(original));
        const string migrations = """
            {"format":1,"services":[],"migrations":[
              {"version":"3.0.4","operation":"set","section":"prefs","key":"old","value":"past"},
              {"version":"3.0.6","operation":"rename","section":"prefs","key":"old","target":"new"},
              {"version":"3.0.6","operation":"remove","section":"prefs","key":"obsolete"},
              {"version":"3.0.7","operation":"default","section":"prefs","key":"new","value":"no"},
              {"version":"3.0.7","operation":"set","section":"extras","key":"mode","value":"1"},
              {"version":"3.0.8","operation":"remove","section":"prefs","key":"new"}
            ]}
            """;
        Reject(() => Read(migrations.Replace("3.0.8", "3.0.4")));
        Reject(() => Read(migrations.Replace("obsolete", "token")));
        Reject(() => Read(migrations.Replace("remove", "shell")));
        var migration = Read(migrations);
        void Write(string path, string text) => File.WriteAllBytes(path, Encoding.Latin1.GetBytes(text));
        migration.Migrate(folder, "3.0.5", "3.0.7", Write);
        Check(Encoding.Latin1.GetString(File.ReadAllBytes(ini)) ==
            "[prefs]\r\nnew=yes\r\n; \u00fc\r\n[server]\r\ntoken=unchanged\r\n[extras]\r\nmode=1\r\n");
        migration.Migrate(folder, "3.0.7", "3.0.7", (_, _) => throw new Exception());
        Reject(() => migration.Migrations[1].Apply("[prefs]\nold=1\nnew=1\n"));
        TestDriver(root);
        TestShare();
        Console.WriteLine("PASS: service lifecycle, rollback, config migrations, driver staging and share approval.");
    }

    private static void TestDriver(string root)
    {
        var install = Path.Combine(root, "drivers");
        var payload = Path.Combine(root, "drivers-new");
        void Create(string directory, string content)
        {
            Directory.CreateDirectory(Path.Combine(directory, "GUI"));
            string[] files = ["GUI/BigBrother Client.exe", "BigBrother Client Daemon.exe", "client-version.txt",
                UpdatePayload.Driver, "additional/Tool.exe"];
            Directory.CreateDirectory(Path.Combine(directory, "additional"));
            foreach (var name in files)
                File.WriteAllText(Path.Combine(directory, name), name == UpdatePayload.Driver ? content : "3.0.5");
            File.WriteAllLines(Path.Combine(directory, UpdatePayload.InventoryName),
                files.Select(f => UpdateSnapshot.Hash(Path.Combine(directory, f)) + "\t" + f));
        }
        Create(install, "old");
        Create(payload, "new");
        var backup = Path.Combine(root, "drivers-backup");
        var snapshot = UpdateSnapshot.Capture(install, backup, (_, _) => "");
        var update = UpdatePayload.Read(payload, "3.0.5");
        Check(UpdatePayload.Read(install, "3.0.5").ReplacementDriver(snapshot) == null);
        var driver = Path.Combine(install, UpdatePayload.Driver);
        var staged = driver + ".bbupdate-" + Guid.NewGuid().ToString("N");
        using (File.OpenRead(driver)) update.Install(install, snapshot, deferredDriver: staged);
        Check(update.ReplacementDriver(snapshot) == UpdateSnapshot.Hash(staged) && File.ReadAllText(driver) == "old");
        Check(UpdatePayload.Executables(["old.exe", "old.dll"], update.NamesInPackage)
            .SequenceEqual(["old.exe", "GUI/BigBrother Client.exe", "BigBrother Client Daemon.exe", "additional/Tool.exe"]));
        snapshot.Restore(install, backup, (_, _, _) => {});
        Check(!File.Exists(staged) && File.ReadAllText(driver) == "old");
    }

    private static void TestShare()
    {
        const string folder = @"\\fileserver\updates";
        const string file = "BigBrother-3.0.5-Client-Update.exe";
        var update = new ClientUpdate("3.0.5", file, folder + @"\BB-0123456789abcdef01234567\" + file, 2, new string('a', 64));
        PublicationFolder.RequireMatch(folder.ToUpperInvariant() + "\\", update);
        foreach (var bad in new[] { @"C:\updates", @"\\?\UNC\server", @"\\server\..\other", @"\\server", @"\\x@ssl\share" })
            Reject(() => PublicationFolder.Validate(bad));
        foreach (var bad in new[] { @"\\other\updates", folder + "-other", folder + @"\..\updates" })
            Reject(() => PublicationFolder.RequireMatch(folder, update with { Location = update.Location.Replace(folder, bad) }));
        Reject(() => PublicationFolder.RequireMatch(folder, update with { Location = update.Location + ".exe" }));
    }
}
