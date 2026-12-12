namespace HandheldOptimiser.PowerService;

/// <summary>
/// Bounded short-lived cache of process IDs to executable paths so 1 Hz frame-rate ticks and overlay
/// queries do not repeatedly open kernel handles for the same running programs every second.
/// </summary>
internal sealed class ProcessPathCache
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(10);
    private const int MaxEntries = 128;

    private readonly Func<int, string?> _reader;
    private readonly TimeSpan _ttl;
    private readonly object _gate = new();
    private readonly Dictionary<int, (string Path, DateTime ExpiresAt)> _entries = [];

    public ProcessPathCache(Func<int, string?> reader, TimeSpan? ttl = null)
    {
        _reader = reader;
        _ttl = ttl ?? DefaultTtl;
    }

    public string? Get(int processId, DateTime now)
    {
        if (processId <= 0)
        {
            return null;
        }

        lock (_gate)
        {
            if (_entries.TryGetValue(processId, out var cached) && now < cached.ExpiresAt)
            {
                return cached.Path;
            }
        }

        var path = _reader(processId);
        lock (_gate)
        {
            if (path is null)
            {
                _entries.Remove(processId);
                return null;
            }

            if (_entries.Count >= MaxEntries && !_entries.ContainsKey(processId))
            {
                PruneExpiredLocked(now);
                if (_entries.Count >= MaxEntries)
                {
                    _entries.Clear();
                }
            }

            _entries[processId] = (path, now + _ttl);
            return path;
        }
    }

    /// <summary>Drops any cached PIDs that have expired so exited processes do not linger.</summary>
    public void PruneExpired(DateTime now)
    {
        lock (_gate)
        {
            PruneExpiredLocked(now);
        }
    }

    private void PruneExpiredLocked(DateTime now)
    {
        List<int>? stale = null;
        foreach (var (pid, entry) in _entries)
        {
            if (now >= entry.ExpiresAt)
            {
                (stale ??= []).Add(pid);
            }
        }

        if (stale is not null)
        {
            foreach (var pid in stale)
            {
                _entries.Remove(pid);
            }
        }
    }
}
