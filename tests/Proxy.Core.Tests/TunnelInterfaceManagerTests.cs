using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using Proxy.Core;
using Proxy.Service;

namespace Proxy.Core.Tests;

public sealed class TunnelInterfaceManagerTests
{
    [Fact]
    public async Task ReservesFreshNamesAndNeverQueuesActiveOrUnownedInterfaces()
    {
        var stale = TunnelInterfaceName.Create();
        var unowned = TunnelInterfaceName.Create();
        var store = new Store(stale, "Another VPN", "Proxy Tunnel other");
        var candidates = new ConcurrentQueue<string>();
        var errors = new ConcurrentQueue<Exception>();
        var manager = new TunnelInterfaceManager(store,
            () => [TunnelInterfaceName.Legacy, stale, unowned, "Another VPN"],
            names =>
            {
                foreach (var name in names)
                    candidates.Enqueue(name);
                return [];
            }, errors.Enqueue);
        var first = manager.Reserve();
        var second = manager.Reserve();
        try
        {
            await manager.CleanupCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(first.Name, second.Name);
            Assert.NotEqual(stale, first.Name);
            Assert.NotEqual(TunnelInterfaceName.Legacy, first.Name);
            Assert.Contains(stale, candidates);
            Assert.DoesNotContain(first.Name, candidates);
            Assert.DoesNotContain(second.Name, candidates);
            Assert.DoesNotContain(unowned, candidates);
            Assert.DoesNotContain("Another VPN", candidates);
            Assert.DoesNotContain("Proxy Tunnel other", candidates);
            Assert.Empty(errors);
        }
        finally
        {
            first.Dispose();
            second.Dispose();
            await manager.CleanupCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ConnectAndDisconnectDoNotWaitForCleanupAndDoNotLoseRequests()
    {
        var stale = TunnelInterfaceName.Create();
        var store = new Store(stale);
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new ConcurrentQueue<Exception>();
        var passes = new ConcurrentQueue<string[]>();
        var manager = new TunnelInterfaceManager(store, () => [],
            names =>
            {
                passes.Enqueue(names.ToArray());
                started.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException();
                return names;
            }, errors.Enqueue);
        var first = manager.Reserve();
        TunnelInterfaceManager.Lease? second = null;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second = await Task.Run(manager.Reserve).WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Run(() => { first.Dispose(); second.Dispose(); }).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.DoesNotContain(first.Name, passes.First());
            Assert.DoesNotContain(second.Name, passes.First());
        }
        finally
        {
            first.Dispose();
            second?.Dispose();
            release.Set();
            await manager.CleanupCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True(passes.Count >= 2);
        Assert.Empty(store.Load());
        Assert.Empty(errors);
    }

    [Fact]
    public async Task RetainsPendingRemovalAcrossRestartsAndForgetsItOnlyAfterConfirmedAbsent()
    {
        var stale = TunnelInterfaceName.Create();
        var store = new Store(stale);
        var errors = new ConcurrentQueue<Exception>();
        var manager = new TunnelInterfaceManager(store, () => [], _ => [], errors.Enqueue);
        var first = manager.Reserve();
        first.Dispose();
        await manager.CleanupCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(stale, store.Load());
        Assert.Contains(first.Name, store.Load());

        var retried = new ConcurrentQueue<string>();
        var restarted = new TunnelInterfaceManager(store, () => [],
            names =>
            {
                foreach (var name in names)
                    retried.Enqueue(name);
                return names;
            }, errors.Enqueue);
        var current = restarted.Reserve();
        try
        {
            await restarted.CleanupCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(stale, retried);
            Assert.Contains(first.Name, retried);
            Assert.Equal([current.Name], store.Load());
            Assert.Empty(errors);
        }
        finally
        {
            current.Dispose();
            await restarted.CleanupCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ReportsCleanupFailuresWithoutFailingConnectionAndRetriesOnDisconnect()
    {
        var stale = TunnelInterfaceName.Create();
        var store = new Store(stale);
        var error = new InvalidOperationException("test failure");
        var errors = new ConcurrentQueue<Exception>();
        var calls = 0;
        var manager = new TunnelInterfaceManager(store, () => [],
            names => Interlocked.Increment(ref calls) == 1 ? throw error : names, errors.Enqueue);
        var lease = manager.Reserve();
        await manager.CleanupCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([error], errors);
        Assert.Contains(stale, store.Load());
        lease.Dispose();
        lease.Dispose();
        await manager.CleanupCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(store.Load());
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(true, "Wintun\0\0", null, OperationalStatus.Down, true)]
    [InlineData(true, "Wintun\0\0", null, OperationalStatus.Up, true)]
    [InlineData(true, "OtherDriver\0\0", null, OperationalStatus.Down, false)]
    [InlineData(false, "Wintun\0\0", null, OperationalStatus.Down, false)]
    [InlineData(true, "Wintun\0\0", "Another VPN", OperationalStatus.Down, false)]
    public void RemovalRequiresExactDeviceIdentityAndWintunDriver(
        bool matchingGuid, string hardwareIds, string? currentName, OperationalStatus status, bool expected)
    {
        var name = TunnelInterfaceName.Create();
        var guid = matchingGuid ? WindowsTunnelAdapterRemoval.AdapterGuid(name) : Guid.NewGuid();
        Assert.Equal(expected, WindowsTunnelAdapterRemoval.CanRemove(name, guid, hardwareIds, currentName, status));
    }

    [Theory]
    [InlineData(OperationalStatus.Up, false)]
    [InlineData(OperationalStatus.Down, true)]
    [InlineData(null, true)]
    public void DoesNotRemoveAnActiveUntrackedLegacyTunnel(OperationalStatus? status, bool expected)
    {
        var name = TunnelInterfaceName.Legacy;
        Assert.Equal(expected, WindowsTunnelAdapterRemoval.CanRemove(name,
            WindowsTunnelAdapterRemoval.AdapterGuid(name), "Wintun", name, status));
    }

    private sealed class Store(params string[] names) : ITunnelInterfaceStore
    {
        private readonly ConcurrentDictionary<string, byte> _names =
            new(names.Select(name => new KeyValuePair<string, byte>(name, 0)), StringComparer.OrdinalIgnoreCase);
        public IReadOnlyCollection<string> Load() => _names.Keys.ToArray();
        public void Remember(string name) => _names[name] = 0;
        public void Forget(string name) => _names.TryRemove(name, out _);
    }
}
