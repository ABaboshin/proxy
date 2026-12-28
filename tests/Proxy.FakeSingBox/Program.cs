using System.Diagnostics;
using System.Runtime.InteropServices;

if (args is ["--companion"])
{
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return 0;
}

if (args.Length == 2)
{
    Console.Error.WriteLine("fake signalling failure");
    return 1;
}

var configuration = await Console.In.ReadToEndAsync();
if (configuration == "fail")
{
    Console.Error.WriteLine("fake startup failure");
    return 2;
}

if (configuration is "wait" or "shared" or "not-ready")
{
    var errorOutput = Console.Error;
    Native.FreeConsole();
    if (!Native.AllocConsole())
    {
        await errorOutput.WriteLineAsync("could not allocate the test console");
        return 3;
    }

    var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Native.Handler handler = signal =>
    {
        if (signal != 1)
            return false;
        stopped.TrySetResult();
        return true;
    };
    if (!Native.SetConsoleCtrlHandler(handler, true))
    {
        await errorOutput.WriteLineAsync("could not register the test console handler");
        return 3;
    }
    if (configuration == "shared")
    {
        var companion = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        companion.ArgumentList.Add("--companion");
        using var companionProcess = Process.Start(companion)
            ?? throw new InvalidOperationException("Could not start the companion.");
        var deadline = Stopwatch.StartNew();
        var consoleProcesses = new uint[3];
        while (Native.GetConsoleProcessList(consoleProcesses, 3) < 2)
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(5) || companionProcess.HasExited)
                throw new InvalidOperationException("The companion did not join the test console.");
            await Task.Delay(50);
        }
    }
    await errorOutput.WriteLineAsync(configuration == "not-ready"
        ? "fake waiting before readiness"
        : "INFO sing-box started (0.01s)");
    await stopped.Task;
    GC.KeepAlive(handler);
    return 0;
}

Console.Error.WriteLine("INFO sing-box started (0.01s)");
await Task.Delay(500);
return 0;

internal static class Native
{
    internal delegate bool Handler(uint signal);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AllocConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetConsoleCtrlHandler(Handler handler, [MarshalAs(UnmanagedType.Bool)] bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint GetConsoleProcessList([Out] uint[] processList, uint processCount);
}
