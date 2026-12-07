namespace Sample.Invoices.Domain.ValueObjects;

/// <summary>
/// An amount of money, held as integer minor units (cents, pence, ...).
/// </summary>
/// <remarks>
/// <para>
/// NEVER float, NEVER double, NEVER decimal-as-a-float. A binary floating point
/// value cannot represent 0.10 exactly, so sums drift by a cent somewhere
/// around the ten-thousandth invoice. Integers do not drift.
/// </para>
/// <para>
/// Domain code has no imports outside Domain/, so the rule it enforces is
/// reported with <see cref="InvoiceRuleViolation"/>, a type that lives in this
/// module. The Application layer translates it into a kernel exception.
/// </para>
/// </remarks>
public sealed record Money
{
    private Money(long minorUnits, string currency)
    {
        MinorUnits = minorUnits;
        Currency = currency;
    }

    /// <summary>The amount in minor units. 150000 with "USD" is 1,500.00 USD.</summary>
    public long MinorUnits { get; }

    /// <summary>ISO 4217 code, upper case.</summary>
    public string Currency { get; }

    public static Money Of(long minorUnits, string currency)
    {
        if (minorUnits < 0)
        {
            throw new InvoiceRuleViolation("An amount cannot be negative.");
        }

        if (currency is not { Length: 3 })
        {
            throw new InvoiceRuleViolation("A currency must be a three-letter ISO 4217 code.");
        }

        return new Money(minorUnits, currency.ToUpperInvariant());
    }

    public override string ToString() => $"{MinorUnits / 100}.{MinorUnits % 100:00} {Currency}";
}
