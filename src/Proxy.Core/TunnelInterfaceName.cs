namespace Proxy.Core;

internal static class TunnelInterfaceName
{
    internal const string Legacy = "Proxy Tunnel";
    private const string Prefix = Legacy + " ";

    internal static string Create() => Prefix + Guid.NewGuid().ToString("N");

    internal static bool IsManaged(string name) =>
        string.Equals(name, Legacy, StringComparison.OrdinalIgnoreCase) ||
        (name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) &&
         Guid.TryParseExact(name[Prefix.Length..], "N", out _));
}
