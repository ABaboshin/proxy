using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Proxy.Core;

internal interface IFirewallBackend : IDisposable
{
    void Replace(IReadOnlyList<FirewallRule> rules);
}

internal sealed class WindowsFirewallBackend : IFirewallBackend
{
    private readonly EngineHandle _engine;
    private readonly Guid _sublayer = Guid.NewGuid();
    private readonly IntPtr _appId;
    private List<ulong> _filterIds = [];
    private bool _disposed;

    internal WindowsFirewallBackend(string applicationPath)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The kill switch requires Windows.");
        if (!Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("The kill switch requires a 64-bit process.");
        if (!Path.IsPathFullyQualified(applicationPath) || !File.Exists(applicationPath))
            throw new FileNotFoundException("The protected application must exist at an absolute path.", applicationPath);

        var session = new Native.Session { Flags = 1 };
        Check(Native.FwpmEngineOpen0(null, 10, IntPtr.Zero, ref session, out var engine), "open WFP session");
        _engine = engine;
        try
        {
            Check(Native.FwpmGetAppIdFromFileName0(applicationPath, out _appId), "identify the SSH application");
            using var allocations = new NativeAllocations();
            var sublayer = new Native.Sublayer
            {
                Key = _sublayer,
                Weight = ushort.MaxValue,
                Display = new Native.DisplayData { Name = allocations.String("Proxy kill switch") }
            };
            Check(Native.FwpmSubLayerAdd0(_engine, ref sublayer, IntPtr.Zero), "add WFP sublayer");
        }
        catch
        {
            if (_appId != IntPtr.Zero)
            {
                var appId = _appId;
                Native.FwpmFreeMemory0(ref appId);
            }
            _engine.Dispose();
            throw;
        }
    }

    public void Replace(IReadOnlyList<FirewallRule> rules)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(rules);
        Check(Native.FwpmTransactionBegin0(_engine, 0), "begin WFP transaction");
        var committed = false;
        try
        {
            foreach (var id in _filterIds)
                Check(Native.FwpmFilterDeleteById0(_engine, id), "remove WFP filter");
            var ids = new List<ulong>(rules.Count);
            foreach (var rule in rules)
                ids.Add(AddFilter(rule));
            Check(Native.FwpmTransactionCommit0(_engine), "commit WFP transaction");
            committed = true;
            _filterIds = ids;
        }
        catch (Exception error) when (!committed)
        {
            var result = Native.FwpmTransactionAbort0(_engine);
            if (result != 0)
                throw new AggregateException("WFP update and transaction rollback both failed.",
                    error, Error(result, "abort WFP transaction"));
            throw;
        }
    }

    private ulong AddFilter(FirewallRule rule)
    {
        using var allocations = new NativeAllocations();
        var conditionSize = Marshal.SizeOf<Native.FilterCondition>();
        var conditions = rule.Conditions.Count == 0 ? IntPtr.Zero : allocations.Allocate(conditionSize * rule.Conditions.Count);
        for (var index = 0; index < rule.Conditions.Count; index++)
        {
            var condition = MakeCondition(rule.Conditions[index], allocations);
            Marshal.StructureToPtr(condition, IntPtr.Add(conditions, index * conditionSize), false);
        }
        var filter = new Native.Filter
        {
            Key = Guid.NewGuid(),
            LayerKey = LayerKey(rule.Layer),
            SublayerKey = _sublayer,
            Display = new Native.DisplayData { Name = allocations.String("Proxy kill switch") },
            Weight = new Native.Value { Type = 1, Data = rule.Weight },
            ConditionCount = (uint)rule.Conditions.Count,
            Conditions = conditions,
            Action = new Native.Action { Type = rule.Permit ? 0x1002u : 0x1001u }
        };
        Check(Native.FwpmFilterAdd0(_engine, ref filter, IntPtr.Zero, out var id), $"add {rule.Layer} WFP filter");
        return id;
    }

    private Native.FilterCondition MakeCondition(FirewallCondition condition, NativeAllocations allocations)
    {
        var result = new Native.FilterCondition();
        switch (condition)
        {
            case LoopbackCondition:
                result.Key = Native.Flags;
                result.Match = 7;
                result.Value = new Native.Value { Type = 3, Data = 1 };
                break;
            case InterfaceCondition item:
                result.Key = Native.LocalInterface;
                var luid = allocations.Allocate(sizeof(long));
                Marshal.WriteInt64(luid, unchecked((long)item.Luid));
                result.Value = new Native.Value { Type = 4, Data = unchecked((ulong)luid.ToInt64()) };
                break;
            case RemoteNetworkCondition item:
                result.Key = Native.RemoteAddress;
                var bytes = item.Network.BaseAddress.GetAddressBytes();
                if (bytes.Length == 4)
                {
                    var mask = uint.MaxValue << (32 - item.Network.PrefixLength);
                    var address = allocations.Allocate(8);
                    Marshal.WriteInt32(address, unchecked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes)));
                    Marshal.WriteInt32(address, 4, unchecked((int)mask));
                    result.Value = new Native.Value { Type = 256, Data = unchecked((ulong)address.ToInt64()) };
                }
                else
                {
                    var address = allocations.Allocate(17);
                    Marshal.Copy(bytes, 0, address, bytes.Length);
                    Marshal.WriteByte(address, 16, (byte)item.Network.PrefixLength);
                    result.Value = new Native.Value { Type = 257, Data = unchecked((ulong)address.ToInt64()) };
                }
                break;
            case ApplicationCondition:
                result.Key = Native.AppId;
                result.Value = new Native.Value { Type = 12, Data = unchecked((ulong)_appId.ToInt64()) };
                break;
            case ProtocolCondition item:
                result.Key = Native.Protocol;
                result.Value = new Native.Value { Type = 1, Data = item.Protocol };
                break;
            case RemotePortCondition item:
                result.Key = Native.RemotePort;
                result.Value = new Native.Value { Type = 2, Data = item.Port };
                break;
            default:
                throw new ArgumentException("Unsupported WFP condition.", nameof(condition));
        }
        return result;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        var status = Native.FwpmEngineClose0(_engine.DangerousGetHandle());
        Check(status, "close WFP session");
        _engine.SetHandleAsInvalid();
        _engine.Dispose();
        var appId = _appId;
        Native.FwpmFreeMemory0(ref appId);
        _disposed = true;
    }

    private static void Check(uint status, string operation)
    {
        if (status != 0)
            throw Error(status, operation);
    }

    private static Exception Error(uint status, string operation) =>
        new Win32Exception(unchecked((int)status), $"Could not {operation} (0x{status:X8}).");

    private static Guid LayerKey(FirewallLayer layer) => layer switch
    {
        FirewallLayer.ConnectV4 => new("c38d57d1-05a7-4c33-904f-7fbceee60e82"),
        FirewallLayer.ConnectV6 => new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4"),
        FirewallLayer.AcceptV4 => new("e1cd9fe7-f4b5-4273-96c0-592e487b8650"),
        FirewallLayer.AcceptV6 => new("a3b42c97-9f04-4672-b87e-cee9c483257f"),
        FirewallLayer.PacketV4 => new("1e5c9fae-8a84-4135-a331-950b54229ecd"),
        FirewallLayer.PacketV6 => new("a3b3ab6b-3564-488c-9117-f34e82142763"),
        FirewallLayer.TransportV4 => new("09e61aea-d214-46e2-9b21-b26b0b2f28c8"),
        FirewallLayer.TransportV6 => new("e1735bde-013f-4655-b351-a49e15762df0"),
        FirewallLayer.IcmpErrorV4 => new("41390100-564c-4b32-bc1d-718048354d7c"),
        FirewallLayer.IcmpErrorV6 => new("7fb03b60-7b8d-4dfa-badd-980176fc4e12"),
        FirewallLayer.ForwardV4 => new("a82acc24-4ee1-4ee1-b465-fd1d25cb10a4"),
        FirewallLayer.ForwardV6 => new("7b964818-19c7-493a-b71f-832c3684d28c"),
        _ => throw new ArgumentOutOfRangeException(nameof(layer))
    };

    private sealed class NativeAllocations : IDisposable
    {
        private readonly List<IntPtr> _pointers = [];
        internal IntPtr Allocate(int size)
        {
            var pointer = Marshal.AllocHGlobal(size);
            _pointers.Add(pointer);
            return pointer;
        }
        internal IntPtr String(string value)
        {
            var pointer = Marshal.StringToHGlobalUni(value);
            _pointers.Add(pointer);
            return pointer;
        }
        public void Dispose()
        {
            foreach (var pointer in _pointers)
                Marshal.FreeHGlobal(pointer);
        }
    }

    internal sealed class EngineHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private EngineHandle() : base(true) { }
        protected override bool ReleaseHandle() => Native.FwpmEngineClose0(handle) == 0;
    }

    internal static class Native
    {
        internal static readonly Guid Flags = new("632ce23b-5167-435c-86d7-e903684aa80c");
        internal static readonly Guid LocalInterface = new("4cd62a49-59c3-4969-b7f3-bda5d32890a4");
        internal static readonly Guid RemoteAddress = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
        internal static readonly Guid AppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971");
        internal static readonly Guid Protocol = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7");
        internal static readonly Guid RemotePort = new("c35a604d-d22b-4e1a-91b4-68f674ee674b");

        [StructLayout(LayoutKind.Sequential)]
        internal struct DisplayData { internal IntPtr Name; internal IntPtr Description; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Session
        {
            internal Guid Key;
            internal DisplayData Display;
            internal uint Flags;
            internal uint Timeout;
            internal uint ProcessId;
            internal IntPtr Sid;
            internal IntPtr Username;
            internal int KernelMode;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Sublayer
        {
            internal Guid Key;
            internal DisplayData Display;
            internal uint Flags;
            internal IntPtr ProviderKey;
            internal Blob ProviderData;
            internal ushort Weight;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Blob { internal uint Size; internal IntPtr Data; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Value { internal int Type; internal ulong Data; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct FilterCondition { internal Guid Key; internal int Match; internal Value Value; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Action { internal uint Type; internal Guid Key; }
        [StructLayout(LayoutKind.Explicit, Size = 16)]
        internal struct Context { [FieldOffset(0)] internal ulong Raw; [FieldOffset(0)] internal Guid Key; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Filter
        {
            internal Guid Key;
            internal DisplayData Display;
            internal uint Flags;
            internal IntPtr ProviderKey;
            internal Blob ProviderData;
            internal Guid LayerKey;
            internal Guid SublayerKey;
            internal Value Weight;
            internal uint ConditionCount;
            internal IntPtr Conditions;
            internal Action Action;
            internal Context Context;
            internal IntPtr Reserved;
            internal ulong Id;
            internal Value EffectiveWeight;
        }

        [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
        internal static extern uint FwpmEngineOpen0(string? server, uint authentication, IntPtr identity, ref Session session, out EngineHandle engine);
        [DllImport("fwpuclnt.dll")]
        internal static extern uint FwpmEngineClose0(IntPtr engine);
        [DllImport("fwpuclnt.dll")]
        internal static extern uint FwpmSubLayerAdd0(EngineHandle engine, ref Sublayer sublayer, IntPtr securityDescriptor);
        [DllImport("fwpuclnt.dll")]
        internal static extern uint FwpmTransactionBegin0(EngineHandle engine, uint flags);
        [DllImport("fwpuclnt.dll")]
        internal static extern uint FwpmTransactionCommit0(EngineHandle engine);
        [DllImport("fwpuclnt.dll")]
        internal static extern uint FwpmTransactionAbort0(EngineHandle engine);
        [DllImport("fwpuclnt.dll")]
        internal static extern uint FwpmFilterAdd0(EngineHandle engine, ref Filter filter, IntPtr securityDescriptor, out ulong id);
        [DllImport("fwpuclnt.dll")]
        internal static extern uint FwpmFilterDeleteById0(EngineHandle engine, ulong id);
        [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
        internal static extern uint FwpmGetAppIdFromFileName0(string path, out IntPtr appId);
        [DllImport("fwpuclnt.dll")]
        internal static extern void FwpmFreeMemory0(ref IntPtr pointer);
    }
}
