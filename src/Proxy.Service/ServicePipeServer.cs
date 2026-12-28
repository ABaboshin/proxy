using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using Microsoft.Extensions.Logging;

namespace Proxy.Service;

internal sealed class ServicePipeServer(ConnectionCoordinator coordinator, ILogger<ServicePipeServer> logger)
{
    private const int MaximumClients = 7;
    internal const PipeAccessRights ClientRights = PipeAccessRights.ReadData | PipeAccessRights.WriteData |
        PipeAccessRights.ReadAttributes | PipeAccessRights.WriteAttributes |
        PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize;
    internal Task RunAsync(CancellationToken stoppingToken) => RunAsync(stoppingToken, CreatePipe);

    internal async Task RunAsync(CancellationToken stoppingToken, Func<bool, NamedPipeServerStream> createPipe)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var slots = new SemaphoreSlim(MaximumClients, MaximumClients);
        var clients = new HashSet<Task>();
        var sync = new object();
        var listener = createPipe(true);
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                await slots.WaitAsync(cancellation.Token).ConfigureAwait(false);
                try { await listener.WaitForConnectionAsync(cancellation.Token).ConfigureAwait(false); }
                catch { slots.Release(); throw; }
                var connected = listener;
                try { listener = createPipe(false); }
                catch { connected.Dispose(); slots.Release(); throw; }
                var client = Task.Run(() => HandleClientAsync(connected, slots, cancellation.Token));
                lock (sync) clients.Add(client);
                _ = client.ContinueWith(completed =>
                {
                    if (completed.IsFaulted)
                        logger.LogError("A service client cleanup failed: {ErrorType}",
                            completed.Exception!.GetBaseException().GetType().Name);
                    lock (sync) clients.Remove(completed);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        finally
        {
            cancellation.Cancel();
            listener.Dispose();
            Task[] remaining;
            lock (sync) remaining = clients.ToArray();
            await Task.WhenAll(remaining).ConfigureAwait(false);
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, SemaphoreSlim slots, CancellationToken stoppingToken)
    {
        try
        {
            using (pipe)
            {
                try
                {
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    readTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                    var request = await PipeProtocol.ReadAsync<ServiceRequest>(pipe, readTimeout.Token).ConfigureAwait(false);
                    var callerProcessId = 0;
                    if (request.Connection?.RemoteAccess is not null)
                    {
                        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var processId))
                            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not identify the initiating client.");
                        callerProcessId = checked((int)processId);
                    }
                    var response = await HandleAsync(request, stoppingToken, callerProcessId).ConfigureAwait(false);
                    using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    writeTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                    await PipeProtocol.WriteAsync(pipe, response, writeTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
                catch (Exception error)
                {
                    logger.LogWarning("A service client request failed: {ErrorType}", error.GetType().Name);
                }
            }
        }
        finally { slots.Release(); }
    }

    private async Task<ServiceResponse> HandleAsync(ServiceRequest request, CancellationToken token, int callerProcessId)
    {
        try
        {
            return request.Operation switch
            {
                "connect" when request.Connection is not null =>
                    new(true, Status: await coordinator.ConnectAsync(request.Connection, token, callerProcessId).ConfigureAwait(false)),
                "disconnect" when request.Connection is null =>
                    new(true, Status: await coordinator.DisconnectAsync(token).ConfigureAwait(false)),
                "status" when request.Connection is null =>
                    new(true, Status: await coordinator.StatusAsync(token).ConfigureAwait(false)),
                "log" when request.Connection is null =>
                    new(true, Log: await coordinator.LogAsync(token).ConfigureAwait(false)),
                _ => new(false, Error: "Unknown or invalid service request.")
            };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && request.Operation == "connect")
        {
            return new(true, Status: await coordinator.StatusAsync(token).ConfigureAwait(false));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning("The service rejected a request: {ErrorType}", error.GetType().Name);
            return new(false, Error: $"The service rejected the request ({error.GetType().Name}).");
        }
        finally
        {
            if (request.Connection?.Credentials?.PrivateKey is { } data)
                CryptographicOperations.ZeroMemory(data);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    private static NamedPipeServerStream CreatePipe(bool first)
    {
        return NamedPipeServerStreamAcl.Create(PipeProtocol.PipeName, PipeDirection.InOut, MaximumClients + 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            0, 0, CreatePipeSecurity(), HandleInheritability.None, 0);
    }

    internal static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        security.SetOwner(system);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            ClientRights, AccessControlType.Allow));
        return security;
    }
}
