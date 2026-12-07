using Sample.Invoices.Domain.Events;
using Sample.Invoices.Domain.ValueObjects;

namespace Sample.Invoices.Domain.Entities;

public enum InvoiceStatus
{
    Issued = 0,
    Paid = 1,
}

/// <summary>
/// The invoice aggregate. Private constructor, named factories, and a buffer of
/// domain events that the caller drains with <see cref="ReleaseEvents"/>.
/// </summary>
public sealed class Invoice
{
    private readonly List<InvoiceDomainEvent> _events = new();

    // Private on purpose: the only ways in are Create (a new invoice, which
    // records an event) and Reconstitute (a stored one, which does not).
    private Invoice(string id, string customer, Money total, InvoiceStatus status, DateTimeOffset issuedAt)
    {
        Id = id;
        Customer = customer;
        Total = total;
        Status = status;
        IssuedAt = issuedAt;
    }

    public string Id { get; }

    public string Customer { get; }

    public Money Total { get; }

    public InvoiceStatus Status { get; private set; }

    public DateTimeOffset IssuedAt { get; }

    public static Invoice Create(string id, string customer, Money total, DateTimeOffset issuedAt)
    {
        if (string.IsNullOrWhiteSpace(customer))
        {
            throw new InvoiceRuleViolation("An invoice needs a customer.");
        }

        if (total.MinorUnits == 0)
        {
            throw new InvoiceRuleViolation("An invoice must have a total above zero.");
        }

        var invoice = new Invoice(id, customer.Trim(), total, InvoiceStatus.Issued, issuedAt);
        invoice._events.Add(new InvoiceCreatedDomainEvent(id, total, issuedAt));
        return invoice;
    }

    /// <summary>
    /// Rebuild an invoice from storage. Records NO events: loading a fact is not
    /// the same as the fact happening again.
    /// </summary>
    public static Invoice Reconstitute(
        string id,
        string customer,
        Money total,
        InvoiceStatus status,
        DateTimeOffset issuedAt) =>
        new(id, customer, total, status, issuedAt);

    public void MarkPaid(DateTimeOffset paidAt)
    {
        if (Status == InvoiceStatus.Paid)
        {
            throw new InvoiceRuleViolation($"Invoice {Id} has already been paid.");
        }

        Status = InvoiceStatus.Paid;
        _events.Add(new InvoicePaidDomainEvent(Id, paidAt));
    }

    /// <summary>Return the events raised since the last call, and clear the buffer.</summary>
    public IReadOnlyList<InvoiceDomainEvent> ReleaseEvents()
    {
        var released = _events.ToArray();
        _events.Clear();
        return released;
    }
}
