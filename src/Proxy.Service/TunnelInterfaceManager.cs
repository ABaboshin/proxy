using Proxy.Core;

namespace Proxy.Service;

internal interface ITunnelInterfaceStore
{
    IReadOnlyCollection<string> Load();
    void Remember(string name);
    void Forget(string name);
}

internal sealed class TunnelInterfaceManager(
    ITunnelInterfaceStore store,
    Func<IReadOnlyCollection<string>> existingNames,
    Func<IReadOnlyCollection<string>, IReadOnlyCollection<string>> removeUnused,
    Action<Exception> reportError)
{
    private readonly object _sync = new();
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _owned = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;
    private bool _cleanupRequested;
    private bool _cleanupRunning;
    private Task _cleanupTask = Task.CompletedTask;

    internal Task CleanupCompletion
    {
        get { lock (_sync) return _cleanupTask; }
    }

    internal Lease Reserve()
    {
        lock (_sync)
        {
            if (!_loaded)
            {
                _owned.UnionWith(store.Load().Where(TunnelInterfaceName.IsManaged));
                _loaded = true;
            }
            var occupied = existingNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
            string name;
            do { name = TunnelInterfaceName.Create(); }
            while (occupied.Contains(name) || _owned.Contains(name) || _active.Contains(name));
            store.Remember(name);
            _owned.Add(name);
            _active.Add(name);
            RequestCleanup();
            return new Lease(this, name);
        }
    }

    private void Release(string name)
    {
        lock (_sync)
        {
            _active.Remove(name);
            RequestCleanup();
        }
    }

    private void RequestCleanup()
    {
        _cleanupRequested = true;
        if (_cleanupRunning)
            return;
        _cleanupRunning = true;
        _cleanupTask = Task.Run(Cleanup);
    }

    private void Cleanup()
    {
        while (true)
        {
            string[] candidates;
            lock (_sync)
            {
                if (!_cleanupRequested)
                {
                    _cleanupRunning = false;
                    return;
                }
                _cleanupRequested = false;
                candidates = _owned.Where(name => !_active.Contains(name))
                    .Append(TunnelInterfaceName.Legacy).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
            try
            {
                var removed = removeUnused(candidates);
                lock (_sync)
                {
                    foreach (var name in removed)
                    {
                        if (_active.Contains(name) || !_owned.Contains(name))
                            continue;
                        store.Forget(name);
                        _owned.Remove(name);
                    }
                }
            }
            catch (Exception error)
            {
                reportError(error);
            }
        }
    }

    internal sealed class Lease(TunnelInterfaceManager owner, string name) : IDisposable
    {
        private int _released;
        internal string Name { get; } = name;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                owner.Release(Name);
        }
    }
}
