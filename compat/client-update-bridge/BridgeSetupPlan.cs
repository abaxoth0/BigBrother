using System.IO;
using System.Security.Cryptography;
using System.ServiceProcess;

namespace frontend.Services;

internal static class BridgeSetup
{
    internal static void RequirePublishedName(ClientUpdate update)
    {
        var name = $"BigBrother-{update.Version}-Client-Setup.exe";
        if (!string.Equals(update.File, name, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(update.Location.Replace('\\', '/')), name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Для перехода требуется опубликованный пакет Client Setup версии " + update.Version + ".");
    }

    internal static void RequireContent(Stream package, ClientUpdate update)
    {
        if (package.Length != update.Size || Convert.ToHexStringLower(SHA256.HashData(package)) != update.Sha256)
            throw new IOException("Размер или SHA-256 локальной копии Client Setup не совпадает с публикацией.");
    }

    internal static void RequireIdentity(string? product, string? description, string? version, string expected)
    {
        if (product?.TrimEnd() != "BigBrother Client" || description?.TrimEnd() != "BigBrother Client Setup" ||
            version?.TrimEnd() != expected)
            throw new IOException("Выбранный файл не соответствует опубликованной версии установщика BigBrother Client.");
    }

    internal static string Tasks(ServiceStartMode start, bool running)
    {
        var tasks = start == ServiceStartMode.Automatic
            ? "serviceautomatic,firewallautomatic" : "servicemanual";
        return running ? tasks + ",startclientservice" : tasks;
    }
}
