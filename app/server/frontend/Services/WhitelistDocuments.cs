using System.IO;

namespace frontend.Services;

internal sealed class WhitelistDocuments(IpcService ipc)
{
    internal async Task OpenAsync(IWhitelistDialogService dialog, string? name, bool temporary,
        Func<string?, string, Task> saved)
    {
        var entries = name == null ? null : await ipc.GetWhitelistEntriesAsync(name);
        await dialog.ShowDialogAsync(name == null ? WhitelistDialogMode.Create : WhitelistDialogMode.Edit,
            async draft =>
            {
                await ipc.CommitWhitelistAsync(name, draft.Name, temporary, draft.Entries);
                var previous = name;
                name = draft.Name;
                await saved(previous, draft.Name);
                return true;
            }, name, entries);
    }

    internal async Task ExportAsync(string destination, IEnumerable<string> names)
    {
        var lines = new List<string>();
        foreach (var name in names)
        {
            lines.Add($"# Whitelist: {name}");
            lines.AddRange(await ipc.GetWhitelistEntriesAsync(name));
            lines.Add("");
        }
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!, Path.GetRandomFileName());
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            using (var writer = new StreamWriter(stream))
            {
                foreach (var line in lines) await writer.WriteLineAsync(line);
            }
            if (File.Exists(destination)) File.Replace(temporary, destination, null);
            else File.Move(temporary, destination);
        }
        finally { File.Delete(temporary); }
    }
}
