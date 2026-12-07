using Sample.Invoices.Domain.Entities;
using Sample.Invoices.Domain.ValueObjects;

namespace Sample.Invoices.Infrastructure.Persistence;

/// <summary>
/// Translates between the Invoice entity and its stored row.
/// </summary>
/// <remarks>
/// Registered with BindInternal, so only this module can resolve it. The
/// service asks for it by type, and nothing outside the module can.
/// </remarks>
public sealed class InvoiceRepository
{
    private readonly InMemoryInvoiceStore _store;

    public InvoiceRepository(InMemoryInvoiceStore store)
    {
        _store = store;
    }

    public Invoice? Find(string id)
    {
        var row = _store.Get(id);
        if (row is null)
        {
            return null;
        }

        return Invoice.Reconstitute(
            row.Id,
            row.Customer,
            Money.Of(row.AmountMinor, row.Currency),
            row.Status,
            row.IssuedAt);
    }

    public void Save(Invoice invoice)
    {
        _store.Put(new InvoiceRow(
            invoice.Id,
            invoice.Customer,
            invoice.Total.MinorUnits,
            invoice.Total.Currency,
            invoice.Status,
            invoice.IssuedAt));
    }
}
