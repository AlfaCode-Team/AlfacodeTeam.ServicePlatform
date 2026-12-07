using Sample.Invoices.Domain.Entities;

namespace Sample.Invoices.Infrastructure.Persistence;

/// <summary>
/// The stored shape of an invoice: primitives only, no value objects. The
/// repository translates between this and the entity.
/// </summary>
public sealed record InvoiceRow(
    string Id,
    string Customer,
    long AmountMinor,
    string Currency,
    InvoiceStatus Status,
    DateTimeOffset IssuedAt);
