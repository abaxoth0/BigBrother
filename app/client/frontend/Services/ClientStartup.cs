namespace frontend.Services;

public static class ClientStartup
{
    internal static bool SupersededBySetup(string id, byte[] journal, string? receipt)
    {
        if (string.IsNullOrEmpty(receipt)) return false;
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(journal));
        return receipt.Split('\n').Contains(id + "=" + hash, StringComparer.OrdinalIgnoreCase);
    }

    public static async Task<bool> StartAsync(int? workerBackendPid, Func<Task<string?>> pendingRecovery,
        Action<string> launchRecovery, Func<int, Task> attachWorker)
    {
        if (workerBackendPid is int pid)
        {
            await attachWorker(pid);
            return true;
        }
        var work = await pendingRecovery();
        if (work != null)
        {
            launchRecovery(work);
            return false;
        }
        return true;
    }
}
