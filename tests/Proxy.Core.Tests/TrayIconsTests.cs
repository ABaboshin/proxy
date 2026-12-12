using Proxy.Service;
using Proxy.Tray;

namespace Proxy.Core.Tests;

public class TrayIconsTests
{
    [Fact]
    public void UsesDistinctIconsForConnectionAndWarningStates()
    {
        using var icons = new TrayIcons();
        var disconnected = icons.ForStatus(ConnectionState.Disconnected, false);
        var connected = icons.ForStatus(ConnectionState.Connected, false);
        var warning = icons.ForStatus(ConnectionState.Faulted, false);

        Assert.Same(disconnected, icons.ForStatus(null, false));
        Assert.Same(warning, icons.ForStatus(ConnectionState.Blocked, false));
        Assert.Same(warning, icons.ForStatus(ConnectionState.Connected, true));

        using var disconnectedImage = disconnected.ToBitmap();
        using var connectedImage = connected.ToBitmap();
        using var warningImage = warning.ToBitmap();
        var x = connectedImage.Width / 2;
        var y = connectedImage.Height / 4;
        Assert.NotEqual(disconnectedImage.GetPixel(x, y), connectedImage.GetPixel(x, y));
        Assert.NotEqual(connectedImage.GetPixel(x, y), warningImage.GetPixel(x, y));
    }
}
