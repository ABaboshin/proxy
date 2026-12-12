using Proxy.Service;

namespace Proxy.Tray;

internal sealed class TrayIcons : IDisposable
{
    private readonly Icon _disconnected = Load("disconnected");
    private readonly Icon _connected = Load("connected");
    private readonly Icon _warning = Load("warning");

    internal Icon ForStatus(ConnectionState? state, bool serviceUnavailable) =>
        serviceUnavailable || state is ConnectionState.Blocked or ConnectionState.Faulted
            ? _warning : state == ConnectionState.Connected ? _connected : _disconnected;

    private static Icon Load(string name)
    {
        using var stream = typeof(TrayIcons).Assembly.GetManifestResourceStream($"Proxy.Tray.Assets.{name}.ico")
            ?? throw new InvalidOperationException($"Missing tray icon: {name}.");
        using var icon = new Icon(stream, SystemInformation.SmallIconSize);
        return (Icon)icon.Clone();
    }

    public void Dispose()
    {
        _disconnected.Dispose();
        _connected.Dispose();
        _warning.Dispose();
    }
}
