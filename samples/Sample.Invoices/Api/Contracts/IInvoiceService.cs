using Sample.Invoices.Application.Dto;

namespace Sample.Invoices.Api.Contracts;

/// <summary>
/// The invoice module's published contract. Other modules may resolve this and
/// nothing else in the module.
/// </summary>
/// <remarks>
/// The repository, the transaction wiring and the event collector are internal
/// bindings. A module that wants invoices asks for this interface, and the
/// kernel refuses any attempt to reach past it.
/// </remarks>
public interface IInvoiceService
{
    Task<InvoiceResponse> CreateAsync(CreateInvoiceRequest request, CancellationToken cancellationToken);

    Task<InvoiceResponse?> FindAsync(string id, CancellationToken cancellationToken);

    Task<InvoiceResponse?> MarkPaidAsync(string id, CancellationToken cancellationToken);
}
