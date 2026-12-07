using AlfacodeTeam.ServicePlatform.Config;
using AlfacodeTeam.ServicePlatform.Database;
using AlfacodeTeam.ServicePlatform.Events;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;
using AlfacodeTeam.ServicePlatform.Security;
using Sample.Invoices.Api.Contracts;
using Sample.Invoices.Api.IntegrationEvents;
using Sample.Invoices.Application.Dto;
using Sample.Invoices.Domain;
using Sample.Invoices.Domain.Entities;
using Sample.Invoices.Domain.ValueObjects;
using Sample.Invoices.Infrastructure.Persistence;

namespace Sample.Invoices.Application.Services;

/// <summary>
/// Invoice use cases. Every mutation follows the same shape: authorise, open a
/// collection and a transaction, do the work inside try, commit, and only then
/// publish integration events.
/// </summary>
public sealed class InvoiceService : IInvoiceService
{
    private const string DefaultCurrencyKey = "INVOICE_DEFAULT_CURRENCY";

    private readonly InvoiceRepository _repository;
    private readonly TransactionManager _transactions;
    private readonly DomainEventCollector _collector;
    private readonly EventBus _eventBus;
    private readonly ConfigRepository _config;
    private readonly Identity _identity;

    // Single public constructor on purpose: the kernel autowires it, and a second
    // constructor with a narrower signature would make the choice non-obvious.
    public InvoiceService(
        InvoiceRepository repository,
        TransactionManager transactions,
        DomainEventCollector collector,
        EventBus eventBus,
        ConfigRepository config,
        Identity identity)
    {
        _repository = repository;
        _transactions = transactions;
        _collector = collector;
        _eventBus = eventBus;
        _config = config;
        _identity = identity;
    }

    public async Task<InvoiceResponse> CreateAsync(CreateInvoiceRequest request, CancellationToken cancellationToken)
    {
        // Authorisation first, always. Security layers in the gateway check the
        // credential; whether THIS caller may act on invoices is decided here.
        RequireSignedIn();

        // Collection opens BEFORE the transaction, so a domain event raised in
        // the transaction has somewhere to go, and is closed in the catch so a
        // failed attempt leaves nothing behind.
        _collector.BeginCollection();
        await _transactions.BeginAsync(cancellationToken).ConfigureAwait(false);

        Invoice invoice;
        try
        {
            var currency = string.IsNullOrEmpty(request.Currency)
                ? _config.Get(DefaultCurrencyKey, "USD")
                : request.Currency;

            // Money.Of and Invoice.Create throw InvoiceRuleViolation. It is
            // caught below, inside the transaction, so it is translated.
            invoice = Invoice.Create(
                Guid.NewGuid().ToString("N"),
                request.Customer,
                Money.Of(request.AmountMinor, currency),
                DateTimeOffset.UtcNow);

            // Collected directly: InvoiceDomainEvent implements the kernel's
            // IDomainEvent, which is the one kernel reference a Domain type may
            // take. No adapter needed.
            foreach (var domainEvent in invoice.ReleaseEvents())
            {
                _collector.Collect(domainEvent);
            }

            _repository.Save(invoice);
            await _transactions.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // CancellationToken.None: if the caller cancelled, the rollback is
            // still the only thing that keeps the transaction from staying open.
            await _transactions.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            _collector.Discard();

            if (e is OperationCanceledException)
            {
                throw;
            }

            throw Translate(e, "invoice.create", "The invoice could not be created.");
        }

        // Closes the collection. The kernel has no domain-event dispatcher, so
        // the released list is not consumed here.
        _collector.Release();

        // Integration events leave the module only AFTER commit. Outside the try:
        // a listener failure must not roll back an invoice that is already saved.
        // DispatchAsync reports listener failures in its return value; this
        // sample does not inspect them.
        await _eventBus.DispatchAsync(
            new InvoiceCreatedIntegrationEvent(
                invoice.Id,
                invoice.Customer,
                invoice.Total.MinorUnits,
                invoice.Total.Currency,
                invoice.IssuedAt),
            cancellationToken).ConfigureAwait(false);

        return InvoiceResponse.From(invoice);
    }

    public Task<InvoiceResponse?> FindAsync(string id, CancellationToken cancellationToken)
    {
        RequireSignedIn();

        var invoice = _repository.Find(id);
        return Task.FromResult(invoice is null ? null : InvoiceResponse.From(invoice));
    }

    public async Task<InvoiceResponse?> MarkPaidAsync(string id, CancellationToken cancellationToken)
    {
        RequireSignedIn();

        // Read outside the transaction; only the write needs the transaction.
        var invoice = _repository.Find(id);
        if (invoice is null)
        {
            return null;
        }

        _collector.BeginCollection();
        await _transactions.BeginAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // Throws InvoiceRuleViolation when the invoice is already paid.
            invoice.MarkPaid(DateTimeOffset.UtcNow);

            foreach (var domainEvent in invoice.ReleaseEvents())
            {
                _collector.Collect(domainEvent);
            }

            _repository.Save(invoice);
            await _transactions.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            await _transactions.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            _collector.Discard();

            if (e is OperationCanceledException)
            {
                throw;
            }

            throw Translate(e, "invoice.pay", "The invoice could not be marked as paid.");
        }

        _collector.Release();
        return InvoiceResponse.From(invoice);
    }

    private void RequireSignedIn()
    {
        // authenticated: false maps to ActionStatus.Unauthenticated, so the
        // window can send the user to sign-in. Forbidden would not.
        if (_identity.IsGuest)
        {
            throw new SecurityException("Sign in to work with invoices.", authenticated: false);
        }
    }

    /// <summary>
    /// Turn a module-internal failure into a kernel exception with a status.
    /// </summary>
    /// <remarks>
    /// A rule violation becomes Invalid (422), so the user sees the rule. Anything
    /// else becomes Failed (500), with a generic message. The original exception is
    /// kept as InnerException for the error log, not shown to the user.
    /// </remarks>
    private static ServiceException Translate(Exception e, string operation, string failureMessage) =>
        e switch
        {
            InvoiceRuleViolation rule => new ServiceException(
                $"{operation}.rejected",
                rule.Message,
                layer: "service.invoice",
                status: ActionStatus.Invalid,
                innerException: rule),

            _ => new ServiceException(
                $"{operation}.failed",
                failureMessage,
                layer: "service.invoice",
                status: ActionStatus.Failed,
                innerException: e),
        };
}
