using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    public event Action<CatalogPeopleChange>? PeopleChanged;

    /// <summary>Reports a successful commit without letting an observer change the outcome of the edit.</summary>
    internal void NotifyPeopleChanged(CatalogPeopleChange change)
    {
        if (PeopleChanged is not { } subscribers) return;
        foreach (Action<CatalogPeopleChange> observer in subscribers.GetInvocationList())
        {
            try { observer(change); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError(ex.ToString()); }
        }
    }

    /// <summary>Commits an edit before delivering its in-process notification.</summary>
    private T WritePeople<T>(Func<SqliteConnection, SqliteTransaction, T> operation,
        Func<T, CatalogPeopleChange> notification, CancellationToken token = default, Func<T, bool>? changed = null)
    {
        T result = Write(operation, token, changed);
        if (changed is null || changed(result)) NotifyPeopleChanged(notification(result));
        return result;
    }
}
