namespace smodr.Services;

/// <summary>A directory list the window shows.</summary>
public enum DirectoryList
{
    Popular,
    Search
}

/// <summary>
///     Directory lists whose last load failed, reloaded when the listener comes back to the window or the network
///     comes back, instead of keeping the error until a manual retry (shoutkit#328, shoutkit-android#384). Only
///     lists retry: a station that failed to play is never restarted from here.
/// </summary>
public sealed class FailedListRetry
{
    private readonly Dictionary<DirectoryList, Func<Task>> _failed = [];
    private readonly Lock _gate = new();
    private bool? _connected;

    /// <summary>The list's last load failed; <paramref name="reload" /> loads it again.</summary>
    public void Failed(DirectoryList list, Func<Task> reload)
    {
        ArgumentNullException.ThrowIfNull(reload);
        lock (_gate)
        {
            _failed[list] = reload;
        }
    }

    /// <summary>The list loaded, or a new request replaced the one that failed.</summary>
    public void Loaded(DirectoryList list)
    {
        lock (_gate)
        {
            _failed.Remove(list);
        }
    }

    /// <summary>The window was activated again: the reloads to run, each once.</summary>
    public IReadOnlyList<Func<Task>> Returned()
    {
        lock (_gate)
        {
            return TakeLocked();
        }
    }

    /// <summary>
    ///     The network status changed: the reloads to run when it came back. Windows repeats the event while
    ///     nothing changed, so only a change to connected counts.
    /// </summary>
    public IReadOnlyList<Func<Task>> NetworkChanged(bool connected)
    {
        lock (_gate)
        {
            var returned = connected && _connected != true;
            _connected = connected;
            return returned ? TakeLocked() : [];
        }
    }

    private Func<Task>[] TakeLocked()
    {
        if (_failed.Count == 0)
        {
            return [];
        }

        Func<Task>[] reloads = [.. _failed.Values];
        _failed.Clear();
        return reloads;
    }
}
