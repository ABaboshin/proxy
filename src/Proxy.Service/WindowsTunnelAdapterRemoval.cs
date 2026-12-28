using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Proxy.Core;

namespace Proxy.Service;

internal sealed class RegistryTunnelInterfaceStore : ITunnelInterfaceStore
{
    private const string KeyPath = @"SOFTWARE\Proxy\TunnelInterfaces";

    public IReadOnlyCollection<string> Load()
    {
        using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
        return key?.GetValueNames() ?? [];
    }

    public void Remember(string name)
    {
        using var key = Registry.LocalMachine.CreateSubKey(KeyPath, writable: true);
        key.SetValue(name, 1, RegistryValueKind.DWord);
    }

    public void Forget(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey(KeyPath, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }
}

internal static class WindowsTunnelAdapterRemoval
{
    private static readonly Guid NetworkClass = new("4d36e972-e325-11ce-bfc1-08002be10318");
    private const int ErrorNoMoreItems = 259;
    private const int ErrorInvalidData = 13;
    private const int ErrorInsufficientBuffer = 122;

    internal static IReadOnlyCollection<string> RemoveUnused(IReadOnlyCollection<string> names, Action<string> log)
    {
        log($"Фоновая очистка интерфейсов: кандидатов {names.Count}; активный зарезервированный туннель исключён.");
        var owned = names.Where(TunnelInterfaceName.IsManaged)
            .ToDictionary(AdapterGuid, name => name);
        var present = NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => Guid.TryParse(adapter.Id, out _))
            .ToDictionary(adapter => Guid.Parse(adapter.Id));
        var networkClass = NetworkClass;
        using var devices = SetupDiGetClassDevs(ref networkClass, null, IntPtr.Zero, 0);
        if (devices.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not enumerate tunnel devices.");
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removable = new List<(DeviceInfo Device, string Name)>();
        for (uint index = 0; ; index++)
        {
            var device = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
            if (!SetupDiEnumDeviceInfo(devices, index, ref device))
            {
                var error = Marshal.GetLastWin32Error();
                if (error == ErrorNoMoreItems)
                    break;
                throw new Win32Exception(error, "Could not enumerate tunnel devices.");
            }
            var hardwareIds = Property(devices, ref device, 1);
            if (!hardwareIds.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Any(id => string.Equals(id, "Wintun", StringComparison.OrdinalIgnoreCase)))
                continue;
            var rawKey = SetupDiOpenDevRegKey(devices, ref device, 1, 0, 2, 0x20019);
            if (rawKey == new IntPtr(-1))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not identify a Wintun device.");
            using var handle = new SafeRegistryHandle(rawKey, ownsHandle: true);
            using var key = RegistryKey.FromHandle(handle);
            if (key.GetValue("NetCfgInstanceId") is not string value || !Guid.TryParse(value, out var guid) ||
                !owned.TryGetValue(guid, out var name))
                continue;
            found.Add(name);
            present.TryGetValue(guid, out var adapter);
            if (!CanRemove(name, guid, hardwareIds, adapter?.Name, adapter?.OperationalStatus))
            {
                log($"Интерфейс «{name}» оставлен без изменений: {(adapter?.OperationalStatus == OperationalStatus.Up && name == TunnelInterfaceName.Legacy ? "активен, а старая версия не записывала владельца" : "текущее имя или идентификатор не соответствует записи владельца")}.");
                continue;
            }
            removable.Add((device, name));
        }

        foreach (var (info, name) in removable)
        {
            var device = info;
            log($"Запрос удаления неиспользуемого интерфейса «{name}».");
            var parameters = new RemoveParameters { Size = 8, Function = 5, Scope = 1 };
            if (!SetupDiSetClassInstallParams(devices, ref device, ref parameters, Marshal.SizeOf<RemoveParameters>()) ||
                !SetupDiCallClassInstaller(5, devices, ref device))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not request stale tunnel removal.");
            log($"Удаление неиспользуемого интерфейса «{name}» запрошено.");
        }
        // Keep pending removals in the ownership store until a later sweep confirms absence.
        var absent = owned.Values.Where(name => !found.Contains(name)).ToArray();
        log($"Фоновая очистка: запрошено удалений {removable.Count}, уже отсутствуют {absent.Length}, оставлены без изменений {found.Count - removable.Count}. Ожидание удаления не выполняется.");
        return absent;
    }

    // Match sing-tun's requested Windows GUID, including its little-endian GUID layout.
    internal static Guid AdapterGuid(string name) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes("wintun" + name)));

    internal static bool CanRemove(string ownedName, Guid interfaceId, string hardwareIds,
        string? currentName, OperationalStatus? status) =>
        TunnelInterfaceName.IsManaged(ownedName) && AdapterGuid(ownedName) == interfaceId &&
        hardwareIds.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Any(id => string.Equals(id, "Wintun", StringComparison.OrdinalIgnoreCase)) &&
        (currentName is null || string.Equals(ownedName, currentName, StringComparison.OrdinalIgnoreCase)) &&
        // Older releases did not record ownership. Only retire their exact, inactive adapter.
        (!string.Equals(ownedName, TunnelInterfaceName.Legacy, StringComparison.OrdinalIgnoreCase) ||
         status != OperationalStatus.Up);

    private static string Property(DeviceInfoSet devices, ref DeviceInfo device, uint property)
    {
        var buffer = new byte[4096];
        if (!SetupDiGetDeviceRegistryProperty(devices, ref device, property, out _, buffer, buffer.Length, out var required))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorInvalidData)
                return "";
            if (error != ErrorInsufficientBuffer)
                throw new Win32Exception(error, "Could not inspect a network device.");
            buffer = new byte[checked((int)required)];
            if (!SetupDiGetDeviceRegistryProperty(devices, ref device, property, out _, buffer, buffer.Length, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not inspect a network device.");
        }
        return Encoding.Unicode.GetString(buffer);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo
    {
        internal int Size;
        internal Guid Class;
        internal uint DeviceInstance;
        internal UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RemoveParameters
    {
        internal int Size;
        internal int Function;
        internal int Scope;
        internal int HardwareProfile;
    }

    private sealed class DeviceInfoSet : SafeHandleZeroOrMinusOneIsInvalid
    {
        private DeviceInfoSet() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => SetupDiDestroyDeviceInfoList(handle);
    }

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern DeviceInfoSet SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(DeviceInfoSet devices, uint index, ref DeviceInfo device);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceRegistryPropertyW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryProperty(DeviceInfoSet devices, ref DeviceInfo device,
        uint property, out uint type, [Out] byte[] buffer, int size, out uint required);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiOpenDevRegKey(DeviceInfoSet devices, ref DeviceInfo device,
        uint scope, uint hardwareProfile, uint keyType, uint access);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiSetClassInstallParamsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiSetClassInstallParams(DeviceInfoSet devices, ref DeviceInfo device,
        ref RemoveParameters parameters, int size);
    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCallClassInstaller(uint function, DeviceInfoSet devices, ref DeviceInfo device);
    [DllImport("setupapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr devices);
}
