using BigBrother.Security;
using System.Text.Json;

namespace frontend.Services;

public static partial class ClientUpdates
{
    internal static async Task<string?> PrepareBundleAsync(string path, Action<string> progress,
        Func<ClientUpdate, Task<UpdateApproval>> approve)
    {
        RequireAdmin();
        RequireLocal(InstallDirectory);
        PrivateDirectory(Root);
        var staging = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        PrivateDirectory(staging);
        try
        {
            using var key = ReleaseSignature.OpenTrustedKey(InstallDirectory);
            var data = await Task.Run(() => ClientUpdateBundle.Import(path, key, privateDirectory: staging));
            if (data["publication_format"]?.GetValue<int>() != 3)
                throw new IOException("Select a standalone client update.");
            var update = data.Deserialize<ClientUpdate>() ?? throw new IOException("Invalid client update.");
            update.Validate();
            if (!update.IsNewerThan(InstalledVersion))
            {
                progress("Установлена актуальная версия.");
                return null;
            }
            var approval = await approve(update);
            return await StageAsync(update, approval, progress, _ => throw new IOException("Cannot read local update."), false);
        }
        finally { Directory.Delete(staging, true); }
    }
}
