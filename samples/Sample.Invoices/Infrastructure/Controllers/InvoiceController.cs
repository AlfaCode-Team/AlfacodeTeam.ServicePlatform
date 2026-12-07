using AlfacodeTeam.ServicePlatform.Pipelines.Actions;
using Sample.Invoices.Api.Contracts;
using Sample.Invoices.Application.Dto;

namespace Sample.Invoices.Infrastructure.Controllers;

/// <summary>
/// Action handlers. Each one checks the shape of its payload, calls the service,
/// and turns the result into an ActionResult. No business rules live here.
/// </summary>
/// <remarks>
/// The kernel binds handlers from module.json. Each handler takes at most one
/// payload, optionally CancellationToken, ActionRequest or Identity, and returns
/// ActionResult, Task of ActionResult or ValueTask of ActionResult. Anything
/// else fails the boot.
/// </remarks>
public sealed class InvoiceController
{
    private readonly IInvoiceService _invoices;

    public InvoiceController(IInvoiceService invoices)
    {
        _invoices = invoices;
    }

    public async Task<ActionResult> Create(CreateInvoiceRequest body, CancellationToken cancellationToken)
    {
        // A shape error returns 422 with the field map. The service is not called.
        var fields = body.Validate();
        if (fields.Count > 0)
        {
            return ActionResult.Invalid(fields);
        }

        var created = await _invoices.CreateAsync(body, cancellationToken).ConfigureAwait(false);
        return ActionResult.Created(created);
    }

    public async Task<ActionResult> Get(InvoiceReference body, CancellationToken cancellationToken)
    {
        var invoice = await _invoices.FindAsync(body.Id, cancellationToken).ConfigureAwait(false);

        return invoice is null
            ? ActionResult.NotFound($"Invoice [{body.Id}] was not found.", "invoice.not_found")
            : ActionResult.Ok(invoice);
    }

    public async Task<ActionResult> Pay(InvoiceReference body, CancellationToken cancellationToken)
    {
        var paid = await _invoices.MarkPaidAsync(body.Id, cancellationToken).ConfigureAwait(false);

        return paid is null
            ? ActionResult.NotFound($"Invoice [{body.Id}] was not found.", "invoice.not_found")
            : ActionResult.Ok(paid);
    }
}
