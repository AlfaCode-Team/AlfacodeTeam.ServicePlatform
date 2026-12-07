namespace Sample.Invoices.Domain;

/// <summary>
/// A business rule the invoice refused. The only exception Domain code throws.
/// </summary>
/// <remarks>
/// The kernel's own <c>DomainException</c> lives in the kernel assembly, and
/// Domain/ may not import it. This type stands in for it. The Application
/// service catches it and rethrows a <c>ServiceException</c>, which the kernel
/// maps to an <c>ActionStatus.Invalid</c> outcome. A plain
/// <c>InvalidOperationException</c> would be classified as a critical internal
/// error and reported to the user as "something went wrong".
/// </remarks>
public sealed class InvoiceRuleViolation : Exception
{
    public InvoiceRuleViolation(string message)
        : base(message)
    {
    }
}
