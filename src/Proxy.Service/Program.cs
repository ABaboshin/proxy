using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Proxy.Service;

if (!OperatingSystem.IsWindows() || !WindowsServiceHelpers.IsWindowsService())
    throw new InvalidOperationException("Proxy.Service must run under the Windows Service Control Manager.");

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options => options.ServiceName = "ProxyService");
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(60));
builder.Services.AddSingleton<IConnectionOperations, ConnectionOperations>();
builder.Services.AddSingleton<ConnectionCoordinator>();
builder.Services.AddSingleton<ServicePipeServer>();
builder.Services.AddHostedService<ServiceWorker>();
await builder.Build().RunAsync();

internal sealed class ServiceWorker(
    ServicePipeServer server, ConnectionCoordinator coordinator, ILogger<ServiceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await server.RunAsync(stoppingToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            logger.LogError("The service control pipe failed: {ErrorType}", error.GetType().Name);
            var status = await coordinator.StatusAsync(CancellationToken.None).ConfigureAwait(false);
            if (status.KillSwitchArmed == false)
                throw;
            try { await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        }
        finally
        {
            var status = await coordinator.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
            if (status.State != ConnectionState.Disconnected)
                logger.LogError("Service shutdown could not cleanly disconnect: {Error}", status.Error);
        }
    }
}
