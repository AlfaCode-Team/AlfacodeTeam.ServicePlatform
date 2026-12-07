using AlfacodeTeam.ServicePlatform.Events.Contracts;

namespace Sample.Invoices.Domain.Events;

/// <summary>
/// Something that happened inside the invoice aggregate. Past tense, internal to
/// the module, and free to carry domain types.
/// </summary>
/// <remarks>
/// <para>
/// IMPLEMENTING <see cref="IDomainEvent"/> IS ALLOWED HERE, and it is the ONE
/// kernel reference anything under <c>Domain/</c> may take. "Domain imports
/// nothing external" is a rule about INFRASTRUCTURE — no database, no HTTP, no
/// vendor SDK, no service, no container. <see cref="IDomainEvent"/> is a marker
/// with a timestamp: no behaviour, no dependencies, nothing to stub in a test.
/// </para>
/// <para>
/// The alternative — an adapter in the Application layer wrapping each domain
/// event in something the collector accepts — is work the rule does not ask for,
/// and it puts a layer of indirection between an entity and the event it has just
/// recorded.
/// </para>
/// </remarks>
public abstract record InvoiceDomainEvent(DateTimeOffset OccurredAt) : IDomainEvent;
