namespace Sample.Invoices.Domain.Events;

public sealed record InvoicePaidDomainEvent(string InvoiceId, DateTimeOffset OccurredAt)
    : InvoiceDomainEvent(OccurredAt);
