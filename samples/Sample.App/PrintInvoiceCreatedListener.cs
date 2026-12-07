using AlfacodeTeam.ServicePlatform.Events.Contracts;

namespace Sample.App;

/// <summary>
/// Prints each invoice.created event the bus delivers.
/// </summary>
/// <remarks>
/// Subscribed by type, so the kernel constructs it in kernel scope. It may use
/// public contracts and ports, not a module's internal bindings.
/// </remarks>
public sealed class PrintInvoiceCreatedListener : IEventListener
{
    public Task HandleAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken)
    {
        Console.WriteLine(
            $"   [event] {integrationEvent.Name} v{integrationEvent.Version} "
            + $"invoiceId={integrationEvent.Payload()["invoiceId"]}");
        return Task.CompletedTask;
    }
}
