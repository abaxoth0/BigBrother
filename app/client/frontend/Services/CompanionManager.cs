using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using Microsoft.Win32;

namespace frontend.Services;

internal sealed class CompanionManager(string install) : ICompanionManager
{
    private static string Name(string id) => "BigBrother Component " + id;
    private string Binary(string id) => UpdateSnapshot.SafePath(install, UpdatePlan.Image(id));
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

    private static void Configure(params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe")) {
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Could not start service configuration.");
        if (!process.WaitForExit(45000))
        {
            process.Kill();
            process.WaitForExit();
            throw new IOException("Service configuration timed out.");
        }
        if (process.ExitCode != 0)
            throw new IOException($"Service configuration failed for {arguments[1]} ({process.ExitCode}).");
    }

    public CompanionService? Inspect(string id)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Name(id));
        if (key == null) return null;
        if (!UpdatePlan.Names.Equals(key.GetValue("ImagePath") as string, "\"" + Binary(id) + "\"") ||
            !UpdatePlan.Names.Equals(key.GetValue("ObjectName") as string, @"NT AUTHORITY\LocalService") ||
            key.GetValue("Type") is not 16 || key.GetValue("Start") is not (2 or 3))
            throw new IOException("Unrecognized service registration: " + Name(id));
        using var service = new ServiceController(Name(id));
        return new(id, key.GetValue("Start") is 2, service.Status != ServiceControllerStatus.Stopped);
    }

    internal void Setup(bool remove)
    {
        var plan = UpdatePlan.Read(install, UpdatePayload.InstalledFiles(install));
        var changes = ServiceChanges.Capture(this, plan, remove ? UpdatePlan.Empty : plan);
        try
        {
            if (remove) changes.Stop(this, false);
            changes.Reconcile(this, false);
        }
        catch
        {
            changes.Stop(this, true);
            changes.Reconcile(this, true);
            throw;
        }
    }

    public void Register(string id, bool automatic)
    {
        var binary = Binary(id);
        if (!File.Exists(binary)) throw new IOException("Missing companion executable.");
        Configure("create", Name(id), "binPath=", "\"" + binary + "\"", "obj=", @"NT AUTHORITY\LocalService",
            "start=", automatic ? "auto" : "demand");
    }

    public void Remove(string id)
    {
        if (Inspect(id) == null) return;
        Configure("delete", Name(id));
        if (!SpinWait.SpinUntil(() => {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Name(id));
            return key == null;
        }, Timeout)) throw new IOException("Windows has not released service: " + Name(id));
    }

    public void Stop(string id)
    {
        using var service = new ServiceController(Name(id));
        if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
        service.WaitForStatus(ServiceControllerStatus.Stopped, Timeout);
    }

    public void Start(string id)
    {
        using var service = new ServiceController(Name(id));
        service.Start();
        service.WaitForStatus(ServiceControllerStatus.Running, Timeout);
    }
}
