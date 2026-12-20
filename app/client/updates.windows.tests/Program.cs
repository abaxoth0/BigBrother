using frontend.Services;
using System.Security.Principal;
using System.ServiceProcess;

if (args is ["--managed-update"])
{
    using var identity = WindowsIdentity.GetCurrent();
    if (!identity.IsSystem) return 1;
    File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "ran.txt"), "ok");
    return 0;
}
if (!Environment.UserInteractive && args.Length == 0)
{
    ServiceBase.Run(new FixtureService());
    return 0;
}

using var user = WindowsIdentity.GetCurrent();
if (args is not ["--test"] || !new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
    throw new InvalidOperationException("Run the self-contained single-file test with --test as administrator.");
string id = "Test" + Guid.NewGuid().ToString("N");
string task = "BigBrother Test " + id;
string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), task);
var manager = new CompanionManager(directory);
string binary = Path.Combine(directory, UpdatePlan.Image(id));
Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
try
{
    File.Copy(Environment.ProcessPath!, binary);
    var next = UpdatePlan.Empty with { Services = [id] };
    var create = ServiceChanges.Capture(manager, UpdatePlan.Empty, next);
    create.Reconcile(manager, false);
    var optional = next with { OptionalServices = [id] };
    ServiceChanges.Configure(manager, optional, id, false).Apply(manager);
    if (manager.Inspect(id) != new CompanionService(id, false, false)) throw new Exception("Did not switch to manual mode.");
    ServiceChanges.Configure(manager, optional, id, null).Apply(manager);
    ServiceChanges.Capture(manager, optional, optional).Reconcile(manager, false);
    if (manager.Inspect(id) != null) throw new Exception("Update reinstalled an optional module.");
    ServiceChanges.Configure(manager, optional, id, true).Apply(manager);
    var retire = ServiceChanges.Capture(manager, next, UpdatePlan.Empty);
    retire.Stop(manager, false);
    retire.Reconcile(manager, false);
    if (manager.Inspect(id) != null) throw new Exception("Companion still registered.");
    retire.Reconcile(manager, true);
    if (manager.Inspect(id)?.Running != true) throw new Exception("Rollback did not restart companion.");
    create.Stop(manager, true);
    create.Reconcile(manager, true);
    Console.WriteLine("PASS: Windows companion creation, start, removal and rollback");
    UpdateSchedule.Register(task, binary);
    dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
    scheduler.Connect();
    dynamic registered = scheduler.GetFolder(@"\").GetTask(task);
    if (registered.Definition.Triggers.Count != 2) throw new Exception("Missing task triggers.");
    registered.Run(null);
    var proof = Path.Combine(Path.GetDirectoryName(binary)!, "ran.txt");
    if (!SpinWait.SpinUntil(() => File.Exists(proof), 30000))
        throw new Exception("Scheduled worker did not run: " + registered.LastTaskResult);
    if (!SpinWait.SpinUntil(() => registered.State != 4, 10000))
        throw new Exception("Scheduled worker did not exit.");
    Console.WriteLine("PASS: Windows scheduled worker ran without an interactive admin prompt");
}
finally
{
    try { UpdateSchedule.Remove(task); }
    finally
    {
        if (manager.Inspect(id)?.Running == true) manager.Stop(id);
        manager.Remove(id);
        Directory.Delete(directory, true);
    }
}
return 0;

sealed class FixtureService : ServiceBase
{
    public FixtureService() => ServiceName = "BigBrother Component " + Path.GetFileNameWithoutExtension(Environment.ProcessPath);
}
