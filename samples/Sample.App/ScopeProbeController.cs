using AlfacodeTeam.ServicePlatform.Pipelines.Actions;
using Sample.Invoices.Infrastructure.Persistence;

namespace Sample.App;

/// <summary>
/// An application action that tries to reach a module's internal repository.
/// The kernel must refuse. Its job is to show scope isolation at runtime.
/// </summary>
/// <remarks>
/// The action names "invoice.generation" in requires, which loads the module
/// into this action's graph. Without that, the repository binding would not
/// exist, and the probe would autowire a fresh, unrelated copy. That would look
/// like success and prove nothing.
/// </remarks>
public sealed class ScopeProbeController
{
    private readonly InvoiceRepository _repository;

    // The constructor parameter is the probe. Building this controller is
    // supposed to fail with ScopeViolationException.
    public ScopeProbeController(InvoiceRepository repository)
    {
        _repository = repository;
    }

    public ActionResult Probe() => ActionResult.Ok();
}
