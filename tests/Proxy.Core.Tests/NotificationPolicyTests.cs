using Proxy.Core;
using Proxy.Service;
using Proxy.Tray;

namespace Proxy.Core.Tests;

public class NotificationPolicyTests
{
    [Fact]
    public void SshOnlyNotificationsDoNotClaimVpnProtectionOrTrafficMonitoring()
    {
        var disconnected = new ServiceStatus(ConnectionState.Disconnected, null, false, null);
        var connected = new ServiceStatus(ConnectionState.Connected, "test", false, null) { WithoutVpn = true };
        var message = Assert.Single(NotificationPolicy.ForStatus(disconnected, connected));
        Assert.Equal("Подключено без VPN", message.Title);
        Assert.Contains("CMD/VNC", message.Message);
        Assert.Empty(NotificationPolicy.ForStatus(connected, connected));
        var lost = connected with { State = ConnectionState.Disconnected, Error = "SSH connection lost." };
        Assert.Contains("прерван", Assert.Single(NotificationPolicy.ForStatus(connected, lost)).Title);
    }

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
