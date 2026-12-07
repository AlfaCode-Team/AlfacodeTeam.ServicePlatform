using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Contracts;
using Sample.Invoices.Api.Contracts;
using Sample.Invoices.Application.Services;
using Sample.Invoices.Infrastructure.Persistence;

namespace Sample.Invoices;

/// <summary>
/// The invoice module. Solves, Requires and Exposes repeat module.json. The
/// kernel checks them against each other at boot.
/// </summary>
public sealed class InvoiceModule : ModuleBase
{
    // The store is a field on the provider, not a binding in the container. The
    // kernel builds one provider per process, and one ModuleContainer per action.
    // A store held in the container would be empty again by the next action.
    private readonly InMemoryInvoiceStore _store = new();

    public override string Solves => "invoice.generation";

    public override IReadOnlyList<string> Requires => Array.Empty<string>();

    public override IReadOnlyList<Type> Exposes => [typeof(IInvoiceService)];

    public override void Register(ModuleContainer container)
    {
        // Internal: only this module's services can resolve the repository. A
        // different module asking for it gets ScopeViolationException.
        container.BindInternal<InvoiceRepository>(_ => new InvoiceRepository(_store));

        // Published: any module that lists this domain in requires[] can resolve
        // IInvoiceService. The concrete class is autowired, and its repository
        // dependency resolves inside this module's scope.
        container.Bind<IInvoiceService, InvoiceService>();
    }
}
