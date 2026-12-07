using System.Net;
using AlfacodeTeam.ServicePlatform.Ports;
using Hkm.Plugin.ServiceHost.Api.Contracts;
using Hkm.Plugin.Transport.Api.Contracts;

namespace Sample.Service;

/// <summary>
/// Runs one listening transport as a hosted component.
/// </summary>
/// <remarks>
/// <para>
/// THE HOST WRITES THIS, AND THAT IS THE DESIGN RATHER THAN AN OMISSION.
/// <c>net.transport</c> knows nothing about process lifecycles and
/// <c>host.service</c> knows nothing about sockets; neither references the other,
/// so neither can be the one to join them. This class is the join, it is twenty
/// lines, and it lives in the host — which is also what lets a deployment run a
/// scheduler as a service with no transport, or a transport under something other
/// than this service host, without either plugin changing.
/// </para>
/// <para>
/// <c>StartAsync</c> RETURNS ONCE THE LISTENERS ARE UP, not when the server stops.
/// A component whose start never returns stops the host from starting anything
/// after it and from reporting itself running — which Windows then kills for failing
/// to start within its wait hint.
/// </para>
/// </remarks>
internal sealed class TransportComponent(
    string name,
    ITransportServer server,
    IConnectionHandler handler,
    ILoggerPort? logger = null) : IHostedComponent, IAsyncDisposable
{
    public string Name { get; } = name;

    /// <summary>What was actually bound. Only meaningful after the start.</summary>
    public IReadOnlyList<EndPoint> BoundEndPoints => server.BoundEndPoints;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await server.StartAsync(handler, cancellationToken);

        foreach (var endPoint in server.BoundEndPoints)
        {
            logger?.Log(LogLevel.Notice, "listener.bound", new Dictionary<string, object?>(2)
            {
                ["listener"] = Name,
                ["endpoint"] = endPoint.ToString(),
            });
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // THE TRANSPORT'S OWN TWO-PHASE STOP: close the listeners, then drain what is
        // in flight. The token carries the service host's single shutdown deadline, so
        // a client that stopped reading cannot hold the whole stop open.
        await server.StopAsync(cancellationToken);
    }

    public ValueTask DisposeAsync() => server.DisposeAsync();
}
