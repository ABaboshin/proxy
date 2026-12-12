using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("Console signalling is only supported on Windows.");
    return 1;
}

if (args.Length != 2 || !int.TryParse(args[0], out var pid) ||
    !long.TryParse(args[1], out var startTicks) || pid <= 0)
{
    Console.Error.WriteLine("Expected a process ID and start time.");
    return 1;
}

try
{
    using var target = Process.GetProcessById(pid);
    if (target.StartTime.ToUniversalTime().Ticks != startTicks || target.HasExited)
        throw new InvalidOperationException("The target process no longer matches.");

    Native.FreeConsole();
    if (!Native.AttachConsole((uint)pid))
        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not attach to the target console.");

    try
    {
        var processes = new uint[3];
        var count = Native.GetConsoleProcessList(processes, (uint)processes.Length);
        if (count != 2 || !processes.Contains((uint)pid) || !processes.Contains((uint)Environment.ProcessId))
            throw new InvalidOperationException("The target console is shared with another process.");
        if (target.HasExited)
            throw new InvalidOperationException("The target process has already exited.");
        if (!Native.SetConsoleCtrlHandler(Native.IgnoreBreak, true))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not configure the console handler.");
        if (!Native.GenerateConsoleCtrlEvent(1, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not signal the target process.");
        if (!target.WaitForExit(15000))
            throw new TimeoutException("The target process did not stop gracefully.");
    }
    finally
    {
        Native.FreeConsole();
    }
    return 0;
}
catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or TimeoutException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

internal static class Native
{
    internal delegate bool Handler(uint signal);
    internal static readonly Handler IgnoreBreak = signal => signal == 1;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint GetConsoleProcessList([Out] uint[] processList, uint processCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetConsoleCtrlHandler(Handler handler, [MarshalAs(UnmanagedType.Bool)] bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroupId);
}
