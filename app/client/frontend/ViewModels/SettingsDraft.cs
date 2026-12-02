namespace frontend.ViewModels;

internal sealed class SettingsDraft
{
    private readonly Dictionary<string, long> _changes = new();
    private readonly HashSet<string> _dirty = new();
    private long _revision;

    public long Revision => Interlocked.Read(ref _revision);
    public bool HasChanges => _dirty.Count != 0;

    public void Edit(string field)
    {
        _changes[field] = Interlocked.Increment(ref _revision);
        _dirty.Add(field);
    }

    public bool CanRefresh(string field, long readRevision) =>
        !_dirty.Contains(field) && _changes.GetValueOrDefault(field) <= readRevision;

    public bool NeedsSave(string field, long saveRevision) =>
        _dirty.Contains(field) && _changes[field] <= saveRevision;

    public void Confirm(string field, long saveRevision)
    {
        if (!NeedsSave(field, saveRevision)) return;
        _dirty.Remove(field);
        _changes[field] = Interlocked.Increment(ref _revision);
    }
}
