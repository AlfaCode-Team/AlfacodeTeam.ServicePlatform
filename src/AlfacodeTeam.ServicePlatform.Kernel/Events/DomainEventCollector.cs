using System;
using System.Collections.Generic;
using AlfacodeTeam.ServicePlatform.Events.Contracts;

namespace AlfacodeTeam.ServicePlatform.Events;

/// <summary>
/// Buffers domain events during a transaction so they can be discarded if it rolls
/// back.
/// </summary>
/// <remarks>
/// <para>
/// THE WHOLE POINT IS <see cref="Discard"/>. An entity records events as it
/// changes; those events describe state that only exists if the transaction
/// commits. Without a buffer, a service that rolls back has already announced
/// changes that were undone — phantom events, which are indistinguishable from
/// real ones to everything downstream.
/// </para>
/// <para>
/// THE MANDATORY SHAPE:
/// </para>
/// <code>
/// collector.BeginCollection();
/// await transaction.BeginAsync(ct);
/// try
/// {
///     var invoice = Invoice.Create(...);
///     foreach (var e in invoice.ReleaseEvents()) collector.Collect(e);
///     await repository.SaveAsync(invoice, ct);
///     await transaction.CommitAsync(ct);
/// }
/// catch
/// {
///     await transaction.RollbackAsync(ct);
///     collector.Discard();      // ALWAYS. Never omit this.
///     throw;
/// }
/// // Integration events are dispatched HERE — after commit, outside the try.
/// </code>
/// <para>
/// Per action, like the transaction manager, and for the same reason.
/// </para>
/// </remarks>
public sealed class DomainEventCollector
{
    private readonly List<IDomainEvent> _pending = new(8);
    private bool _active;

    /// <summary>Is a collection open?</summary>
    public bool IsCollecting => _active;

    /// <summary>How many events are buffered.</summary>
    public int Count => _pending.Count;

    /// <summary>
    /// Open a collection. Call it immediately BEFORE beginning the transaction.
    /// </summary>
    public void BeginCollection()
    {
        _pending.Clear();
        _active = true;
    }

    /// <summary>
    /// Buffer an event.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// No collection is open. This throws rather than buffering anyway, because an
    /// event collected outside a collection has no transaction whose outcome
    /// decides whether it is real — so it can be neither discarded nor safely
    /// released, and the quiet choice would be to leak it into the next
    /// collection.
    /// </exception>
    public void Collect(IDomainEvent domainEvent)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);

        if (!_active)
        {
            throw new InvalidOperationException(
                "Cannot collect a domain event outside a collection. Call BeginCollection() before "
                + "TransactionManager.BeginAsync(), and Discard() in the catch block.");
        }

        _pending.Add(domainEvent);
    }

    /// <summary>
    /// Take the buffered events and close the collection. Call after a successful
    /// commit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// NOTHING IN THE KERNEL CALLS THIS, AND THAT IS DELIBERATE. There is no
    /// domain-event dispatcher, because a domain event is INTERNAL to one module:
    /// the kernel does not know what any of them mean, and a kernel that delivered
    /// them would be deciding a module's internal control flow on its behalf.
    /// </para>
    /// <para>
    /// The owning SERVICE calls this after its commit and decides what the events
    /// are for. The three things they are usually for:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// deriving the INTEGRATION events to announce — the domain event says what
    /// happened in the module's own language, the integration event says it in
    /// primitives for everyone else;
    /// </description></item>
    /// <item><description>
    /// writing an audit trail, in one place, from a list that is complete by
    /// construction;
    /// </description></item>
    /// <item><description>
    /// updating a read model or a projection the module owns.
    /// </description></item>
    /// </list>
    /// <para>
    /// A service that collects events and never releases them still gets the one
    /// guarantee that matters: <see cref="Discard"/> on the failure path means
    /// nothing was announced for a transaction that rolled back.
    /// </para>
    /// </remarks>
    public IReadOnlyList<IDomainEvent> Release()
    {
        var released = _pending.ToArray();
        _pending.Clear();
        _active = false;
        return released;
    }

    /// <summary>
    /// Throw the buffered events away. Call in EVERY catch block that rolls back.
    /// </summary>
    public void Discard()
    {
        _pending.Clear();
        _active = false;
    }
}
