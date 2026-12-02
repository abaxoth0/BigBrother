using frontend.ViewModels;

internal static class SettingsDraftTests
{
    internal static void Run()
    {
        var draft = new SettingsDraft();
        var loading = draft.Revision;
        draft.Edit("address");
        draft.Edit("port");
        var saving = draft.Revision;
        draft.Confirm("address", saving);
        if (!draft.HasChanges || draft.NeedsSave("address", saving) || !draft.NeedsSave("port", saving))
            throw new Exception("A partial save must retain only failed fields.");
        if (draft.CanRefresh("address", loading) || draft.CanRefresh("port", draft.Revision))
            throw new Exception("A stale read or a failed save must preserve the draft.");
        draft.Edit("port");
        draft.Confirm("port", saving);
        if (!draft.HasChanges || draft.NeedsSave("port", saving))
            throw new Exception("Edits during save must survive its old acknowledgement.");
        draft.Confirm("port", draft.Revision);
        if (draft.HasChanges || !draft.CanRefresh("port", draft.Revision))
            throw new Exception("Successful retry must clear the remaining field.");
        Console.WriteLine("Settings draft tests passed: partial save, refresh, concurrent edits and retry.");
    }
}
