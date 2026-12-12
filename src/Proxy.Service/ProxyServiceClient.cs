using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Proxy.Service;

public sealed class ProxyServiceClient
{
    public async Task<ServiceStatus> ConnectAsync(ConnectRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return (await SendAsync(new ServiceRequest("connect", request), cancellationToken).ConfigureAwait(false)).Status
            ?? throw new InvalidDataException("The service did not return a status.");
    }

    public async Task<ServiceStatus> DisconnectAsync(CancellationToken cancellationToken = default) =>
        (await SendAsync(new ServiceRequest("disconnect"), cancellationToken).ConfigureAwait(false)).Status
            ?? throw new InvalidDataException("The service did not return a status.");

    public async Task<ServiceStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        (await SendAsync(new ServiceRequest("status"), cancellationToken).ConfigureAwait(false)).Status
            ?? throw new InvalidDataException("The service did not return a status.");

    public async Task<string> GetLogAsync(CancellationToken cancellationToken = default) =>
        (await SendAsync(new ServiceRequest("log"), cancellationToken).ConfigureAwait(false)).Log
            ?? throw new InvalidDataException("The service did not return a log.");

    private static Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken) =>
        SendAsync(request, PipeProtocol.PipeName, cancellationToken);

    internal static async Task<ServiceResponse> SendAsync(ServiceRequest request, string pipeName, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The service requires Windows.");
        using var pipe = new NamedPipeClientStream(".", pipeName, ServicePipeServer.ClientRights, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        await pipe.ConnectAsync(connectTimeout.Token).ConfigureAwait(false);
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner is null || !owner.IsWellKnown(WellKnownSidType.LocalSystemSid))
            throw new UnauthorizedAccessException("The service pipe is not owned by LocalSystem.");
        await PipeProtocol.WriteAsync(pipe, request, cancellationToken).ConfigureAwait(false);
        var response = await PipeProtocol.ReadAsync<ServiceResponse>(pipe, cancellationToken).ConfigureAwait(false);
        if (!response.Success)
            throw new InvalidOperationException(response.Error ?? "The service rejected the request.");
        return response;
    }
}
