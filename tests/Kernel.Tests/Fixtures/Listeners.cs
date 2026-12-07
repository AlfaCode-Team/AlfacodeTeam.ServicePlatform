using AlfacodeTeam.ServicePlatform.Events.Contracts;

namespace KernelTests.Fixtures;

/// <summary>Collects what listeners did. Bound into the container as an instance.</summary>
public sealed class ListenerLog
{
    public List<string> Items { get; } = new();
}

public sealed class RecordingListener : IEventListener
{
    private readonly ListenerLog _log;

    public RecordingListener(ListenerLog log) => _log = log;

    public Task HandleAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken)
    {
        _log.Items.Add("handled:" + integrationEvent.Name);
        return Task.CompletedTask;
    }
}

public sealed class ThrowingListener : IEventListener
{
    private readonly ListenerLog _log;

    public ThrowingListener(ListenerLog log) => _log = log;

    public Task HandleAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("listener exploded");
}

/// <summary>Parameterless, so the only thing that can stop it running is the scope rule.</summary>
public sealed class BillingOnlyListener : IEventListener
{
    public Task HandleAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}
