using Sample.Invoices.Domain.Entities;

namespace Sample.Invoices.Application.Dto;

/// <summary>The read model handed back to callers. Never the entity itself.</summary>
public sealed record InvoiceResponse(
    string Id,
    string Customer,
    long AmountMinor,
    string Currency,
    string Status,
    DateTimeOffset IssuedAt)
{
    public static InvoiceResponse From(Invoice invoice) => new(
        invoice.Id,
        invoice.Customer,
        invoice.Total.MinorUnits,
        invoice.Total.Currency,
        invoice.Status.ToString(),
        invoice.IssuedAt);
}
