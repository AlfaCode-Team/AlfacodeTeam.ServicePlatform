namespace Sample.Invoices.Application.Dto;

/// <summary>
/// The payload for <c>invoice.create</c>. Shape checks live here, next to the
/// fields they check, and the controller turns the result into a 422.
/// </summary>
/// <remarks>
/// Only shape is checked here (blank, zero, wrong length). Business rules are
/// the Domain's job, and they fire later, inside the transaction.
/// </remarks>
public sealed record CreateInvoiceRequest(string Customer, long AmountMinor, string? Currency)
{
    public IReadOnlyDictionary<string, string> Validate()
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(Customer))
        {
            fields["customer"] = "Customer is required.";
        }

        if (AmountMinor <= 0)
        {
            fields["amountMinor"] = "Amount must be greater than zero, in minor units (cents).";
        }

        if (!string.IsNullOrEmpty(Currency) && Currency.Length != 3)
        {
            fields["currency"] = "Currency must be a three-letter code, such as USD.";
        }

        return fields;
    }
}
