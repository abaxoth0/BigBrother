using System.IO;
using System.Text.RegularExpressions;

namespace frontend.Services;

internal sealed class UpdatePayload
{
    internal const string InventoryName = "client-payload-v2.txt";
    private const string VersionName = "client-version.txt";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    // Unversioned extractors shipped this fixed set before inventories were supported.
    internal static readonly string[] LegacyFiles = ReadLegacyNames();

    private static string[] ReadLegacyNames()
    {
        using var reader = new StreamReader(typeof(UpdatePayload).Assembly.GetManifestResourceStream(
            "BigBrother.Update.LegacyFiles") ?? throw new InvalidOperationException("Missing embedded legacy update layout."));
        return reader.ReadToEnd().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    private readonly string root;
    private readonly Dictionary<string, string> files;

    private UpdatePayload(string root, Dictionary<string, string> files)
    {
        this.root = root;
        this.files = files;
    }

    internal UpdatePlan Plan => UpdatePlan.Read(root, files);
    internal IEnumerable<string> NamesInPackage => files.Keys;

    internal static Dictionary<string, string> InstalledFiles(string destination)
    {
        var path = UpdateSnapshot.SafePath(destination, InventoryName);
        return File.Exists(path) ? ReadInventory(path) : LegacyFiles.ToDictionary(name => name, _ => "", Names);
    }

    internal static string[] Executables(IEnumerable<string> previous, IEnumerable<string> incoming) =>
        previous.Union(incoming, Names)
            .Where(path => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToArray();

    internal const string Driver = "WinDivert64.sys";

    internal string? ReplacementDriver(UpdateSnapshot snapshot)
    {
        var old = snapshot.Files.SingleOrDefault(f => Names.Equals(f.Name, Driver));
        if (old == null) return null;
        if (!files.TryGetValue(Driver, out var hash))
            throw new IOException("The update cannot retire the active WinDivert driver.");
        return Names.Equals(old.Hash, hash) ? null : hash;
    }

    private static readonly HashSet<string> ReservedRoots = new(Names) {
        "config", "data", "logs", "config.ini", "client_sigkey.key", "whitelist.txt",
        "backup", "temp", "runner", "payload", "transaction.json", "transaction.json.new",
        "snapshot.json", "update.lock", "extract.log", InventoryName
    };
    private static readonly char[] InvalidNameCharacters = ['<', '>', ':', '"', '\\', '|', '?', '*', '~'];
    private static readonly Regex Device = new(@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|CLOCK\$|COM[0-9¹²³]|LPT[0-9¹²³])\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool ManagedPath(string name)
    {
        var parts = name.Split('/');
        if (ReservedRoots.Contains(parts[0]) || parts[0].StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
            name.Contains(".bbupdate-", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (var part in parts)
        {
            if (part.Length is 0 or > 255 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(InvalidNameCharacters) >= 0 || part.Any(char.IsControl) ||
                Device.IsMatch(part.Split('.')[0].TrimEnd(' ')))
                return false;
        }
        return true;
    }

    private static Dictionary<string, string> ReadInventory(string path)
    {
        if (new FileInfo(path).Length > 1024 * 1024) throw new IOException("Update file inventory is too large.");
        var entries = new Dictionary<string, string>(Names);
        foreach (string line in File.ReadLines(path))
        {
            if (line.Length < 66 || line[64] != '\t' || !line[..64].All(char.IsAsciiHexDigit) ||
                !ManagedPath(line[65..]) || !entries.TryAdd(line[65..], line[..64]))
                throw new IOException("Invalid or duplicate entry in the update file inventory: " + line);
        }
        if (!entries.ContainsKey(VersionName) || !entries.ContainsKey("GUI/BigBrother Client.exe") ||
            !entries.ContainsKey("BigBrother Client Daemon.exe"))
            throw new IOException("The update file inventory is missing a required client component.");
        return entries;
    }

    internal static UpdatePayload Read(string root, string version, Action<string, bool>? checkAccess = null)
    {
        var extracted = new HashSet<string>(Names);
        void Inspect(string directory)
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Update payload contains a link or junction: " + path);
                bool isDirectory = attributes.HasFlag(FileAttributes.Directory);
                checkAccess?.Invoke(path, isDirectory);
                if (isDirectory) Inspect(path);
                else if (!extracted.Add(Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/')))
                    throw new IOException("Duplicate file in the update payload: " + path);
            }
        }

        UpdateSnapshot.RejectLinks(root);
        Inspect(root);
        var inventory = UpdateSnapshot.SafePath(root, InventoryName);
        bool hasInventory = extracted.Remove(InventoryName);
        var files = hasInventory ? ReadInventory(inventory) : LegacyFiles.ToDictionary(name => name, _ => "", Names);
        foreach (var name in extracted)
            if (!files.ContainsKey(name)) throw new IOException("Unexpected file in the update payload: " + name);
        foreach (var (name, expectedHash) in files)
        {
            if (!extracted.Contains(name)) throw new IOException("Missing file in the update payload: " + name);
            var hash = UpdateSnapshot.Hash(UpdateSnapshot.SafePath(root, name));
            if (hasInventory && !Names.Equals(hash, expectedHash))
                throw new IOException("Update file failed SHA-256 verification: " + name);
            files[name] = hash;
        }
        if (File.ReadAllText(UpdateSnapshot.SafePath(root, VersionName)).Trim() != version)
            throw new IOException("Update payload version mismatch.");
        if (!hasInventory)
            File.WriteAllLines(inventory, files.Select(entry => entry.Value + "\t" + entry.Key));
        return new(root, files);
    }

    internal void ValidateDestination(string destination)
    {
        foreach (var name in files.Keys.Append(InventoryName))
        {
            var path = UpdateSnapshot.SafePath(destination, name);
            if (Directory.Exists(path))
                throw new IOException("An update file would replace a directory: " + name);
            for (var parent = Path.GetDirectoryName(path); parent != null && !Names.Equals(parent, destination);
                parent = Path.GetDirectoryName(parent))
                if (File.Exists(parent))
                    throw new IOException("An update directory would replace a file: " + parent);
        }
    }

    internal void RecordAddedPaths(UpdateSnapshot snapshot)
    {
        var existing = snapshot.Files.Select(file => file.Name).ToHashSet(Names);
        var added = new HashSet<string>(Names);
        foreach (var name in files.Keys.Append(InventoryName))
        {
            for (var path = name.Replace('/', Path.DirectorySeparatorChar); !string.IsNullOrEmpty(path);
                path = Path.GetDirectoryName(path))
            {
                if (existing.Contains(path)) break;
                added.Add(path);
            }
        }
        snapshot.AddedPaths = added.ToList();
    }

    internal void Install(string destination, UpdateSnapshot snapshot, Func<string, FileStream>? createFile = null,
        Action<string, UpdateFile?>? prepare = null, string? deferredDriver = null)
    {
        ValidateDestination(destination);
        var previous = snapshot.Files.Where(file => !file.Directory).ToDictionary(
            file => file.Name.Replace(Path.DirectorySeparatorChar, '/'), Names);
        var owned = InstalledFiles(destination);
        foreach (string name in files.Keys)
            if (previous.ContainsKey(name) && !owned.ContainsKey(name))
                throw new IOException("An existing unmanaged file occupies the update destination: " + name);

        foreach (var (name, originalHash) in owned)
        {
            if (files.ContainsKey(name) || !previous.TryGetValue(name, out var old)) continue;
            // A prior package hash establishes ownership before retirement.
            if (!Names.Equals(originalHash, old.Hash)) continue;
            File.Delete(UpdateSnapshot.SafePath(destination, name));
        }

        foreach (var name in files.Keys.Append(InventoryName))
        {
            previous.TryGetValue(name, out var old);
            if (old != null && files.TryGetValue(name, out var hash) && Names.Equals(old.Hash, hash)) continue;
            UpdateSnapshot.Replace(UpdateSnapshot.SafePath(root, name),
                deferredDriver != null && Names.Equals(name, Driver) ? deferredDriver : UpdateSnapshot.SafePath(destination, name), createFile,
                path => prepare?.Invoke(path, old));
        }
    }
}
