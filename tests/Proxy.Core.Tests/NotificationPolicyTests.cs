using Proxy.Core;
using Proxy.Service;
using Proxy.Tray;

namespace Proxy.Core.Tests;

public class NotificationPolicyTests
{
    [Fact]
    public void WarnsOnceForSlowTrafficAndOnlyReportsActualRecovery()
    {
        var normal = new ServiceStatus(ConnectionState.Connected, "test", true, null, ThroughputState.Normal);
        var slow = normal with { Throughput = ThroughputState.PossiblySlow };
        Assert.Contains("замедлено", Assert.Single(NotificationPolicy.ForStatus(normal, slow)).Title);
        Assert.Empty(NotificationPolicy.ForStatus(slow, slow));
        Assert.Contains("восстановилась", Assert.Single(NotificationPolicy.ForStatus(slow, normal)).Title);
        Assert.Empty(NotificationPolicy.ForStatus(slow, slow with { Throughput = ThroughputState.Idle }));
    }

    [Fact]
    public void WarnsWhenProtectionOrMonitoringFails()
    {
        var connected = new ServiceStatus(ConnectionState.Connected, "test", true, null, ThroughputState.Normal);
        Assert.Contains("Проблема", Assert.Single(NotificationPolicy.ForStatus(connected,
            connected with { State = ConnectionState.Blocked, Throughput = null })).Title);
        Assert.Contains("недоступна", Assert.Single(NotificationPolicy.ForStatus(connected,
            connected with { Throughput = ThroughputState.Unavailable })).Title);
    }
}
