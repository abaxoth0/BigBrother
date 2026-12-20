using frontend.Services;
using System.Security.Principal;
using System.Runtime.Versioning;

[SupportedOSPlatform("windows")]
internal static class OperatorAccess
{
    internal static async Task CheckAsync(bool authorized)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Run this check with a standard account.");

        using var ipc = new IpcService();
        if (!authorized)
        {
            if (await ipc.ConnectAsync())
                throw new Exception("An unrelated user connected to the management pipe.");
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!(await ipc.GetServerStatusAsync()).IsRunning)
        {
            if (timeout.IsCancellationRequested)
                throw new IOException("The operator could not query server status. " + ipc.LastError);
            await Task.Delay(250);
        }

        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ipc.Resubscribed += () => subscribed.TrySetResult();
        ipc.StartEventSubscription();
        await subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await ipc.GetClientsAsync();
        var logs = await ipc.GetLogPathAsync();
        using var log = File.Open(Directory.EnumerateFiles(logs, "*.log").First(),
            FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var original = await ipc.GetPublicationVerificationAsync();
        try
        {
            await ipc.SetPublicationVerificationAsync(!original);
            if (await ipc.GetPublicationVerificationAsync() == original)
                throw new Exception("Publication verification did not change.");
        }
        finally
        {
            await ipc.SetPublicationVerificationAsync(original);
        }
    }
}
