using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AlfacodeTeam.ServicePlatform.Events.Contracts;

/// <summary>
/// Something that happened inside ONE module's domain.
/// </summary>
/// <remarks>
/// <para>
/// Lives in the module's <c>Domain/Events/</c>, is recorded by an entity as it
/// changes state, and is collected DURING the transaction. Its constructor may
/// take the module's own value objects, because nothing outside the module will
/// ever see it.
/// </para>
/// <para>
/// IMPLEMENTING THIS IS THE ONE KERNEL REFERENCE A <c>Domain/</c> TYPE MAY TAKE.
/// "Domain imports nothing external" is about INFRASTRUCTURE — no database, no
/// HTTP, no vendor SDK, no service, no container. This interface is a marker with
/// a timestamp: no behaviour, no dependencies, nothing to stub in a test. A domain
/// event implements it directly:
/// </para>
/// <code>
/// public sealed record InvoiceCreated(InvoiceId Id, Money Total) : IDomainEvent
/// {
///     public DateTimeOffset OccurredAt { get; } = DateTimeOffset.UtcNow;
/// }
/// </code>
/// <para>
/// Writing an adapter in the Application layer to wrap a domain event in
/// something the collector accepts is work the rule does not ask for, and it puts
/// a layer of indirection between an entity and the event it recorded. The PHP
/// kernel's domain events implement its equivalent contract for the same reason.
/// </para>
/// <para>
/// Discarded on rollback. A domain event describes a state change, so an event
/// that survives a rolled-back transaction is a record of something that did not
/// happen — and the handler that acts on it is acting on a lie.
/// </para>
/// </remarks>
public interface IDomainEvent
{
    /// <summary>When it happened.</summary>
    DateTimeOffset OccurredAt { get; }
}

/// <summary>
/// Something that happened, announced to OTHER modules.
/// </summary>
/// <remarks>
/// <para>
/// Lives in the module's <c>Api/IntegrationEvents/</c> and is part of its public
/// surface. Dispatched only AFTER a successful commit.
/// </para>
/// <para>
/// PRIMITIVES ONLY IN THE PAYLOAD. A subscribing module does not have your value
/// objects, and if it did it would be coupled to your internals — which is the
/// thing modules exist to prevent. Strings, numbers, booleans, dates, and
/// collections of those.
/// </para>
/// <para>
/// <see cref="Version"/> IS NOT DECORATION. An integration event is a contract
/// with code you do not control and may not be able to redeploy at the same time.
/// When the shape changes, the version changes, and a subscriber can tell which
/// shape it received instead of silently reading a field that is no longer there.
/// </para>
/// </remarks>
public interface IIntegrationEvent
{
    /// <summary>
    /// The stable event name subscribers register against, e.g.
    /// <c>invoice.created</c>. It must match the module's <c>emits[]</c>.
    /// </summary>
    string Name { get; }

    /// <summary>The payload shape version, e.g. <c>1.0</c>.</summary>
    string Version { get; }

    /// <summary>When it happened.</summary>
    DateTimeOffset OccurredAt { get; }

    /// <summary>The payload as primitives, for logging and for a transactional outbox.</summary>
    IReadOnlyDictionary<string, object?> Payload();
}

/// <summary>
/// Handles an integration event from another module.
/// </summary>
/// <remarks>
/// <para>
/// A listener is resolved from the container of the action that dispatched the
/// event, so it may take constructor dependencies like anything else.
/// </para>
/// <para>
/// A LISTENER MUST BE SAFE TO RUN TWICE. The bus isolates failures and the caller
/// may retry, so delivery is at-least-once. Make the handler idempotent — key the
/// work on the event's own identity rather than assuming it is the first time.
/// </para>
/// <para>
/// A LISTENER MUST NOT ASSUME IT RUNS INSIDE THE SENDER'S TRANSACTION. It does
/// not: the event is dispatched after commit, deliberately. If the listener needs
/// atomicity it opens its own unit of work.
/// </para>
/// </remarks>
public interface IEventListener
{
    /// <summary>Handle the event.</summary>
    Task HandleAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken);
}
