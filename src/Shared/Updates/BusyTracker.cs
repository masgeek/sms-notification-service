namespace FeeSyncer.Shared;

/// <summary>
/// Counts named units of work that must not be interrupted by an update restart
/// (a sync job, a payment completion, a fee-processor deploy).
/// </summary>
public sealed class BusyTracker
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _active = new(StringComparer.Ordinal);

    public bool IsBusy
    {
        get { lock (_gate) return _active.Count > 0; }
    }

    public string[] Reasons
    {
        get { lock (_gate) return [.. _active.Keys.Order(StringComparer.Ordinal)]; }
    }

    /// <summary>Marks <paramref name="reason"/> busy until the returned scope is disposed.</summary>
    public IDisposable Begin(string reason)
    {
        lock (_gate)
            _active[reason] = _active.GetValueOrDefault(reason) + 1;

        return new Scope(this, reason);
    }

    private void End(string reason)
    {
        lock (_gate)
        {
            var remaining = _active.GetValueOrDefault(reason) - 1;
            if (remaining <= 0)
                _active.Remove(reason);
            else
                _active[reason] = remaining;
        }
    }

    private sealed class Scope(BusyTracker owner, string reason) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.End(reason);
        }
    }
}
