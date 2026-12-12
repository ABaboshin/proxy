using Proxy.Core;

namespace Proxy.Core.Tests;

public class SingBoxRoutingSessionTests
{
    private static string FakeExecutable => Path.Combine(AppContext.BaseDirectory, "Proxy.FakeSingBox.exe");
    private static string SignalHelper => Path.Combine(AppContext.BaseDirectory, "Proxy.ConsoleSignal.exe");

    [Fact]
    public async Task StartsAndObservesTheRoutingProcessWithoutWritingTheConfigurationToDisk()
    {
        await using var session = await SingBoxRoutingSession.StartProcessAsync(
            FakeExecutable, SignalHelper, "test-configuration", CancellationToken.None);

        Assert.Equal(0, await session.Completion);
        Assert.Contains("sing-box started", session.GetLog());
    }

    [Fact]
    public async Task SurfacesStartupFailureAndItsLog()
    {
        var exception = await Assert.ThrowsAsync<SingBoxStartupException>(() =>
            SingBoxRoutingSession.StartProcessAsync(FakeExecutable, SignalHelper, "fail", CancellationToken.None));

        Assert.Contains("fake startup failure", exception.Log);
        Assert.DoesNotContain("fake startup failure", exception.Message);
    }

    [Fact]
    public async Task RejectsMissingExecutable()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            SingBoxRoutingSession.StartProcessAsync(
                Path.Combine(AppContext.BaseDirectory, "missing.exe"), SignalHelper, "test", CancellationToken.None));
    }

    [Fact]
    public async Task StopsTheIsolatedRoutingProcessGracefully()
    {
        var session = await SingBoxRoutingSession.StartProcessAsync(
            FakeExecutable, SignalHelper, "wait", CancellationToken.None);

        await session.DisposeAsync();
        Assert.Equal(0, await session.Completion);
    }

    [Fact]
    public async Task ReportsWhenGracefulShutdownFailsAndStopsItsChild()
    {
        var session = await SingBoxRoutingSession.StartProcessAsync(
            FakeExecutable, FakeExecutable, "wait", CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await session.DisposeAsync());

        Assert.Contains("forcibly stopped", exception.Message);
        Assert.Contains("fake signalling failure", exception.InnerException!.Message);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task HonorsCancellationBeforeStartingAProcess()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SingBoxRoutingSession.StartProcessAsync(
                FakeExecutable, SignalHelper, "test", cancellation.Token));
    }

    [Fact]
    public async Task RefusesToSignalAConsoleSharedWithAnotherProcess()
    {
        var session = await SingBoxRoutingSession.StartProcessAsync(
            FakeExecutable, SignalHelper, "shared", CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await session.DisposeAsync());

        Assert.Contains("shared with another process", exception.InnerException!.Message);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
