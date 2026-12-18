using System.IO;

namespace frontend.Services;

internal static class UpdateSchedule
{
    internal static void Register(string name, string client)
    {
        dynamic scheduler = Connect();
        dynamic root = scheduler.GetFolder(@"\");
        dynamic task = scheduler.NewTask(0);
        task.RegistrationInfo.Description = "Проверка подписанных обновлений клиента BigBrother.";
        task.Settings.StartWhenAvailable = true;
        task.Settings.DisallowStartIfOnBatteries = false;
        task.Settings.StopIfGoingOnBatteries = false;
        task.Settings.ExecutionTimeLimit = "PT1H";
        task.Settings.MultipleInstances = 2;
        dynamic periodic = task.Triggers.Create(1);
        periodic.StartBoundary = DateTime.Now.AddMinutes(1).ToString("s", System.Globalization.CultureInfo.InvariantCulture);
        periodic.Repetition.Interval = "PT30M";
        dynamic boot = task.Triggers.Create(8);
        boot.Delay = "PT2M";
        dynamic action = task.Actions.Create(0);
        action.Path = client;
        action.WorkingDirectory = Path.GetDirectoryName(client);
        action.Arguments = "--managed-update";
        const int createOrUpdate = 6, serviceAccount = 5;
        root.RegisterTaskDefinition(name, task, createOrUpdate, "SYSTEM", null, serviceAccount);
    }

    internal static void Remove(string name)
    {
        try { Connect().GetFolder(@"\").DeleteTask(name, 0); }
        catch (FileNotFoundException) { }
    }

    private static dynamic Connect()
    {
        dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        scheduler.Connect();
        return scheduler;
    }
}
