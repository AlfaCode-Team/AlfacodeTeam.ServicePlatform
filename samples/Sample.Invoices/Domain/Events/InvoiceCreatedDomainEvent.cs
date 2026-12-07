using Sample.Invoices.Domain.ValueObjects;

namespace Sample.Invoices.Domain.Events;

public sealed record InvoiceCreatedDomainEvent(string InvoiceId, Money Total, DateTimeOffset OccurredAt)
    : InvoiceDomainEvent(OccurredAt);
