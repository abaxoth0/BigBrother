using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace frontend.Services;

internal sealed record UpdatePlan(int Format, string[] Services, IniMigration[] Migrations)
{
    public string[] OptionalServices { get; init; } = [];

    internal const string Name = "client-components.json";
    internal static readonly UpdatePlan Empty = new(1, [], []);
    internal static string Image(string id) => $"Components/{id}.exe";
    internal static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static UpdatePlan Read(string root, IReadOnlyDictionary<string, string> inventory)
    {
        if (!inventory.TryGetValue(Name, out var digest)) return Empty;
        var path = UpdateSnapshot.SafePath(root, Name);
        if (new FileInfo(path).Length > 256 * 1024 || !Names.Equals(digest, UpdateSnapshot.Hash(path)))
            throw new IOException("Invalid component inventory.");
        var plan = JsonSerializer.Deserialize<UpdatePlan>(File.ReadAllBytes(path), new JsonSerializerOptions {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 8
        });
        if (plan == null || plan.Format != 1 || plan.Services == null || plan.Migrations == null ||
            plan.OptionalServices == null || plan.OptionalServices.Length > 64 ||
            plan.OptionalServices.Distinct(Names).Count() != plan.OptionalServices.Length ||
            plan.OptionalServices.Except(plan.Services, Names).Any() ||
            plan.Services.Length > 64 || plan.Services.Distinct(Names).Count() != plan.Services.Length)
            throw new IOException("Unsupported client component plan.");
        foreach (var id in plan.Services)
        {
            if (id == null || !Regex.IsMatch(id, @"^[A-Za-z][A-Za-z0-9_-]{0,47}\z") ||
                !inventory.TryGetValue(Image(id), out var hash) ||
                !Names.Equals(hash, UpdateSnapshot.Hash(UpdateSnapshot.SafePath(root, Image(id)))))
                throw new IOException("Expected an inventory-owned companion service executable.");
        }
        Version last = new(0, 0);
        foreach (var migration in plan.Migrations)
        {
            if (migration == null || !Version.TryParse(migration.Version, out var version) ||
                version.Build < 0 || version.Revision != -1 || version < last)
                throw new IOException("Invalid migration order.");
            migration.Validate();
            last = version;
        }
        return plan;
    }

    internal void Migrate(string install, string from, string to, Action<string, string> write)
    {
        var start = Version.Parse(from);
        var end = Version.Parse(to);
        var changes = Migrations.Where(m => Version.Parse(m.Version) > start && Version.Parse(m.Version) <= end).ToArray();
        if (changes.Length == 0) return;
        var file = UpdateSnapshot.SafePath(install, "config/config.ini");
        if (!File.Exists(file)) return;
        // The daemon reads a byte-oriented INI file. Preserve unrelated bytes and line endings.
        var original = File.ReadAllText(file, Encoding.Latin1);
        var text = original;
        foreach (var change in changes) text = change.Apply(text);
        if (text != original) write(file, text);
    }
}

internal sealed record IniMigration(string Version, string Operation, string Section, string Key,
    string? Value = null, string? Target = null)
{
    internal void Validate()
    {
        static bool Name(string? text) => text != null && Regex.IsMatch(text, @"^[A-Za-z][A-Za-z0-9_.-]{0,63}\z");
        static bool Allowed(string? key) => Name(key) && key!.ToLowerInvariant() is not
            ("fingerprint" or "token" or "password" or "username" or "private_key");
        if (!Name(Section) || !Allowed(Key) || !(Operation switch {
            "set" or "default" => Target == null && Value != null && Regex.IsMatch(Value, @"^[ -~]{0,512}\z"),
            "remove" => Target == null && Value == null,
            "rename" => Allowed(Target) && Value == null,
            _ => false
        })) throw new IOException("Unsupported configuration migration.");
    }

    internal string Apply(string text)
    {
        var lines = Regex.Split(text, "(?<=\n)").ToList();
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var start = -1;
        var end = lines.Count;
        var found = -1;
        bool targetExists = false;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith('['))
            {
                if (start >= 0 && end == lines.Count) end = i;
                if (UpdatePlan.Names.Equals(line, "[" + Section + "]"))
                {
                    if (start >= 0) throw new IOException("Duplicate configuration section.");
                    start = i;
                }
                continue;
            }
            if (start < 0 || i >= end || !line.Contains('=')) continue;
            var name = line[..line.IndexOf('=')].Trim();
            if (UpdatePlan.Names.Equals(name, Target)) targetExists = true;
            if (!UpdatePlan.Names.Equals(name, Key)) continue;
            if (found >= 0) throw new IOException("Duplicate configuration key.");
            found = i;
        }
        if (found >= 0)
        {
            if (Operation == "rename" && targetExists) throw new IOException("Configuration rename conflict.");
            if (Operation == "rename") lines[found] = Target + lines[found][lines[found].IndexOf('=')..];
            if (Operation == "remove") lines.RemoveAt(found);
            if (Operation == "set") lines[found] = Key + "=" + Value + newline;
        }
        else if (Operation is "default" or "set")
        {
            var prefix = end > 0 && !string.Concat(lines.Take(end)).EndsWith('\n') && text.Length > 0 ? newline : "";
            if (start == -1) prefix += "[" + Section + "]" + newline;
            lines.Insert(end, prefix + Key + "=" + Value + newline);
        }
        return string.Concat(lines);
    }
}

public sealed record CompanionService(string Id, bool Automatic, bool Running);

internal interface ICompanionManager
{
    CompanionService? Inspect(string id);
    void Stop(string id);
    void Remove(string id);
    void Register(string id, bool automatic);
    void Start(string id);
}

public sealed record ServiceChanges(CompanionService[] Before, CompanionService[] After)
{
    internal static ServiceChanges Capture(ICompanionManager manager, UpdatePlan installed, UpdatePlan incoming)
    {
        var before = new List<CompanionService>();
        var after = new List<CompanionService>();
        foreach (var id in installed.Services.Union(incoming.Services, UpdatePlan.Names))
        {
            var current = manager.Inspect(id);
            if (current != null)
            {
                if (!installed.Services.Contains(id, UpdatePlan.Names))
                    throw new IOException($"Service already exists outside this installation: {id}");
                before.Add(current);
            }
            if (incoming.Services.Contains(id, UpdatePlan.Names) &&
                (current != null || !incoming.OptionalServices.Contains(id, UpdatePlan.Names)))
                after.Add(current ?? new CompanionService(id, true, true));
        }
        return new(before.ToArray(), after.ToArray());
    }

    internal static ServiceChanges Configure(ICompanionManager manager, UpdatePlan plan, string id, bool? automatic)
    {
        if (!plan.Services.Contains(id, UpdatePlan.Names) ||
            (automatic == null && !plan.OptionalServices.Contains(id, UpdatePlan.Names)))
            throw new IOException("Invalid component selection.");
        var current = manager.Inspect(id);
        CompanionService[] before = current == null ? [] : [current];
        CompanionService[] after = automatic is bool start ? [new(id, start, start)] : [];
        return new(before, after);
    }

    internal void Apply(ICompanionManager manager)
    {
        try
        {
            Stop(manager, false);
            Reconcile(manager, false);
        }
        catch
        {
            Stop(manager, true);
            Reconcile(manager, true);
            throw;
        }
    }

    internal void Stop(ICompanionManager manager, bool recovery)
    {
        var services = recovery ? Before.Concat(After).DistinctBy(s => s.Id, UpdatePlan.Names) : Before;
        foreach (var service in services.Reverse())
            if (manager.Inspect(service.Id)?.Running == true) manager.Stop(service.Id);
    }

    internal void Reconcile(ICompanionManager manager, bool rollback)
    {
        var desired = rollback ? Before : After;
        var obsolete = (rollback ? After : Before).ExceptBy(desired.Select(s => s.Id), s => s.Id, UpdatePlan.Names);
        foreach (var service in obsolete)
            if (manager.Inspect(service.Id) != null) manager.Remove(service.Id);
        foreach (var service in desired)
        {
            var existing = manager.Inspect(service.Id);
            if (existing != null && existing.Automatic != service.Automatic)
            {
                if (existing.Running) manager.Stop(service.Id);
                manager.Remove(service.Id);
                existing = null;
            }
            if (existing == null) manager.Register(service.Id, service.Automatic);
            if (service.Running && existing?.Running != true) manager.Start(service.Id);
            if (manager.Inspect(service.Id) != service)
                throw new IOException($"Could not restore companion service: {service.Id}");
        }
    }
}

internal static class PublicationFolder
{
    internal static string Validate(string path)
    {
        var folder = path.TrimEnd('\\');
        if (!folder.StartsWith(@"\\", StringComparison.Ordinal) || folder.Length > 1900 ||
            folder[2..].Split('\\') is not { Length: >= 2 } parts ||
            !Regex.IsMatch(parts[0], @"^[a-zA-Z0-9][a-zA-Z0-9.-]*\z") ||
            parts.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') ||
                p.IndexOfAny([':', '/', '*', '?', '"', '<', '>', '|', '@', '%']) >= 0 || p.Any(char.IsControl)))
            throw new IOException("Укажите общую папку обновлений в формате \\\\сервер\\папка.");
        return folder;
    }

    internal static void RequireMatch(string folder, ClientUpdate update)
    {
        var prefix = Validate(folder) + "\\";
        if (!update.Location.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            update.Location[prefix.Length..].Split('\\') is not [var subfolder, var file] ||
            !Regex.IsMatch(subfolder, @"^BB-[0-9a-f]{24}\z") ||
            file != update.File || file != $"BigBrother-{update.Version}-Client-Update.exe")
            throw new IOException("Пакет не входит в разрешённую папку автоматических обновлений.");
    }
}
