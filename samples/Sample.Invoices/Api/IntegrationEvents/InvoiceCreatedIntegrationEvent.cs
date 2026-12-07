using AlfacodeTeam.ServicePlatform.Events.Contracts;

namespace Sample.Invoices.Api.IntegrationEvents;

/// <summary>
/// Published to other modules after the invoice commits.
/// </summary>
/// <remarks>
/// PRIMITIVES ONLY. Other modules do not have this module's value objects, so
/// <c>Money</c> is flattened to minor units and a currency code.
/// </remarks>
public sealed record InvoiceCreatedIntegrationEvent(
    string InvoiceId,
    string Customer,
    long AmountMinor,
    string Currency,
    DateTimeOffset OccurredAt) : IIntegrationEvent
{
    public string Name => "invoice.created";

    public string Version => "1.0";

    public IReadOnlyDictionary<string, object?> Payload() => new Dictionary<string, object?>(5, StringComparer.Ordinal)
    {
        ["invoiceId"] = InvoiceId,
        ["customer"] = Customer,
        ["amountMinor"] = AmountMinor,
        ["currency"] = Currency,
        ["occurredAt"] = OccurredAt.ToString("O"),
    };
}
