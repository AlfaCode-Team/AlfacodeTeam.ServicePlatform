using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Events.Contracts;
using AlfacodeTeam.ServicePlatform.Ports;

namespace AlfacodeTeam.ServicePlatform.Events;

/// <summary>
/// Delivers integration events to subscribed listeners, each in isolation.
/// </summary>
/// <remarks>
/// <para>
/// SUBSCRIPTIONS ARE APPLICATION-LIFETIME; LISTENERS ARE NOT. A module registers
/// its subscriptions once, in <c>Boot()</c>, so the routing table is fixed and
/// shareable. The listener OBJECTS are resolved per dispatch, from the container
/// of the action that raised the event — the only container their dependencies
/// exist in.
/// </para>
/// <para>
/// That split is why <see cref="ForContainer"/> exists, and the PHP kernel records
/// what its absence cost: a bus that only ever saw the application-lifetime
/// container could not construct any listener that had constructor arguments. It
/// fell back to <c>new</c>, that threw for want of arguments, and the bus logged
/// it as a failing listener — so the event was dropped and the log blamed the
/// listener's constructor, which was fine. Projects worked around it by
/// hand-assembling listeners into the port bindings.
/// </para>
/// <para>
/// A SUBSCRIPTION ALSO REMEMBERS WHICH MODULE MADE IT, and that is not in the PHP
/// original. Without it, a listener is resolved at kernel scope — so a listener
/// belonging to module M that needs M's own repository (bound with
/// <c>BindInternal</c>, as a repository should be) is refused by the very scope
/// rule that is meant to protect M from everyone ELSE. Recording the subscribing
/// module and resolving in that scope makes the common case work and keeps the
/// guarantee: the listener reaches its own module's internals and no other
/// module's.
/// </para>
/// <para>
/// <see cref="DispatchAsync"/> RETURNS THE FAILURES, AND A CALLER THAT RECORDS
/// DELIVERY MUST CHECK. Isolation is correct — one broken listener must not stop
/// the others — but isolation gets read as success. The PHP kernel documents the
/// consequence precisely: a listener threw, the bus swallowed it exactly as
/// designed, and a transactional outbox then marked the row dispatched because
/// <c>dispatch()</c> had returned normally. The row was consumed, never retried,
/// and a real tenant membership was lost permanently — while the outbox row said
/// the delivery went fine. A void return left the caller no way to know.
/// </para>
/// <para>
/// THE LOGGER IS OPTIONAL AND IS NOT DEFAULTED TO A NULL OBJECT. An exception
/// that is both swallowed and silently unlogged is indistinguishable from an event
/// that was never dispatched. Defaulting to <see cref="NullLogger"/> would make
/// that the out-of-the-box behaviour, so the kernel takes <c>null</c> and the
/// absence is visible in the wiring.
/// </para>
/// </remarks>
public sealed class EventBus
{
    /// <summary>One registration: a listener, and the module that asked for it.</summary>
    private sealed record Subscription(Type ListenerType, string Scope);

    private static readonly IReadOnlyDictionary<Type, Exception> NoFailures =
        new Dictionary<Type, Exception>(0);

    private readonly IResolver _resolver;
    private readonly ILoggerPort? _logger;

    /// <summary>
    /// Event name to its subscriptions.
    /// </summary>
    /// <remarks>
    /// SHARED BY REFERENCE with the per-module views <see cref="ForModule"/>
    /// returns, so every module's subscriptions accumulate into one table; and
    /// COPIED BY VALUE into the per-action views <see cref="ForContainer"/>
    /// returns, which are read-only. The two are different on purpose: the first
    /// is being built, the second is being read.
    /// </remarks>
    private readonly Dictionary<string, List<Subscription>> _subscribers;

    /// <summary>
    /// The module whose <c>Boot()</c> is currently subscribing, recorded on each
    /// subscription so its listeners resolve in its own scope. Empty on the root
    /// bus and on a per-action view.
    /// </summary>
    private readonly string _subscribingScope;

    public EventBus(IResolver resolver, ILoggerPort? logger = null)
    {
        ArgumentNullException.ThrowIfNull(resolver);

        _resolver = resolver;
        _logger = logger;
        _subscribers = new Dictionary<string, List<Subscription>>(StringComparer.Ordinal);
        _subscribingScope = string.Empty;
    }

    private EventBus(
        IResolver resolver,
        ILoggerPort? logger,
        Dictionary<string, List<Subscription>> subscribers,
        string subscribingScope)
    {
        _resolver = resolver;
        _logger = logger;
        _subscribers = subscribers;
        _subscribingScope = subscribingScope;
    }

    /// <summary>
    /// A view that attributes every subscription to <paramref name="moduleScope"/>.
    /// </summary>
    /// <remarks>
    /// Handed to each module in its boot context. The subscription table is shared
    /// by reference, so all modules write into one routing table.
    /// </remarks>
    public EventBus ForModule(string moduleScope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleScope);
        return new EventBus(_resolver, _logger, _subscribers, moduleScope);
    }

    /// <summary>
    /// A view of this bus that resolves listeners from a per-action container.
    /// </summary>
    /// <remarks>
    /// The subscription table is copied BY VALUE, which is correct precisely
    /// because subscribing only happens during materialization, before any action
    /// has built a view. A later subscription could not be seen — and there is no
    /// supported way to make one.
    /// </remarks>
    public EventBus ForContainer(IResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);

        var copy = new Dictionary<string, List<Subscription>>(_subscribers.Count, StringComparer.Ordinal);
        foreach (var pair in _subscribers)
        {
            copy[pair.Key] = new List<Subscription>(pair.Value);
        }

        return new EventBus(resolver, _logger, copy, string.Empty);
    }

    /// <summary>Subscribe a listener to an event. Called from a module's <c>Boot()</c>.</summary>
    public void Subscribe(string eventName, Type listenerType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentNullException.ThrowIfNull(listenerType);

        if (!typeof(IEventListener).IsAssignableFrom(listenerType))
        {
            throw new ArgumentException(
                $"{listenerType.FullName} is subscribed to [{eventName}] but does not implement "
                + $"{nameof(IEventListener)}.",
                nameof(listenerType));
        }

        if (listenerType.IsAbstract || listenerType.IsInterface)
        {
            throw new ArgumentException(
                $"{listenerType.FullName} is subscribed to [{eventName}] but is abstract and cannot be "
                + "constructed.",
                nameof(listenerType));
        }

        if (!_subscribers.TryGetValue(eventName, out var listeners))
        {
            listeners = new List<Subscription>(2);
            _subscribers[eventName] = listeners;
        }

        // De-duplicated by listener TYPE. A module booted twice, or a listener
        // subscribed in two places, would otherwise handle each event twice —
        // which for anything that sends, charges or writes is the kind of
        // duplicate nobody notices in testing.
        if (listeners.All(s => s.ListenerType != listenerType))
        {
            listeners.Add(new Subscription(listenerType, _subscribingScope));
        }
    }

    /// <summary>Subscribe a listener to an event.</summary>
    public void Subscribe<TListener>(string eventName)
        where TListener : IEventListener =>
        Subscribe(eventName, typeof(TListener));

    /// <summary>Which listeners are registered for an event. For diagnostics and tests.</summary>
    public IReadOnlyList<Type> ListenersFor(string eventName) =>
        _subscribers.TryGetValue(eventName, out var listeners)
            ? listeners.Select(static s => s.ListenerType).ToArray()
            : Array.Empty<Type>();

    /// <summary>Every event name with at least one subscriber.</summary>
    public IReadOnlyCollection<string> SubscribedEvents => _subscribers.Keys.ToArray();

    /// <summary>
    /// Deliver an event to every subscriber, isolating each one's failure.
    /// </summary>
    /// <returns>
    /// Listener type to the exception it raised. EMPTY when every subscriber
    /// handled the event. A caller that records delivery — an outbox, a relay —
    /// MUST check this and re-queue rather than consume.
    /// </returns>
    public async Task<IReadOnlyDictionary<Type, Exception>> DispatchAsync(
        IIntegrationEvent integrationEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);

        if (!_subscribers.TryGetValue(integrationEvent.Name, out var listeners) || listeners.Count == 0)
        {
            return NoFailures;
        }

        Dictionary<Type, Exception>? failures = null;

        foreach (var subscription in listeners)
        {
            try
            {
                var listener = (IEventListener)ResolveListener(subscription);
                await listener.HandleAsync(integrationEvent, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The action was cancelled. Stop delivering and let the caller see
                // the cancellation — swallowing it here would report the remaining
                // listeners as failed when they were simply never run.
                throw;
            }
            catch (Exception e)
            {
                failures ??= new Dictionary<Type, Exception>(2);
                failures[subscription.ListenerType] = e;

                _logger?.Exception(
                    LogLevel.Error,
                    "Integration event listener failed",
                    e,
                    new Dictionary<string, object?>(4)
                    {
                        ["listener"] = subscription.ListenerType.FullName,
                        ["listener_scope"] = subscription.Scope,
                        ["event"] = integrationEvent.Name,
                        ["version"] = integrationEvent.Version,
                    });
            }
        }

        return failures ?? NoFailures;
    }

    /// <summary>
    /// Build a listener, preferring the container, and in its own module's scope.
    /// </summary>
    /// <remarks>
    /// <para>
    /// NOT GATED ON <c>Has()</c>, which is the PHP kernel's recorded bug:
    /// <c>Has</c> reports only what is EXPLICITLY bound, so an ordinary listener
    /// class — which nobody binds by name because the container can autowire it —
    /// was reported absent and constructed with <c>new</c>. That works for a
    /// listener with no constructor arguments and throws for every other one. Ask
    /// the container first and let it autowire.
    /// </para>
    /// <para>
    /// RESOLVED IN THE SUBSCRIBING MODULE'S SCOPE, which is what lets a listener
    /// take its own module's repository. At kernel scope that same constructor is
    /// refused by the scope rule meant to protect the module from others.
    /// </para>
    /// <para>
    /// AND THERE IS NO <c>new</c> FALLBACK. The PHP kernel has one, because its
    /// container's <c>has()</c> gate made the container path fail for any ordinary
    /// unbound listener class; this container autowires an unbound concrete class,
    /// so the fallback would never be the thing that saves a working listener —
    /// it would only ever fire when the container had a REASON to refuse.
    /// </para>
    /// <para>
    /// And then it does real damage. A listener with both a parameterless
    /// constructor and a greedy one, whose dependency is unbound, would be built
    /// by <c>new</c> WITHOUT that dependency: the event is handled, nothing
    /// throws, nothing is logged, and the handler quietly does half its job. That
    /// is the precise defect class this codebase is written against, so the
    /// container's own exception is rethrown untouched instead.
    /// </para>
    /// </remarks>
    private object ResolveListener(Subscription subscription)
    {
        var listenerType = subscription.ListenerType;

        var resolved = _resolver is ModuleContainer scoped && subscription.Scope.Length > 0
            ? scoped.MakeInScope(listenerType, subscription.Scope)
            : _resolver.Make(listenerType);

        if (resolved is IEventListener)
        {
            return resolved;
        }

        throw new InvalidOperationException(
            $"The container resolved {listenerType.FullName} to a {resolved.GetType().FullName}, "
            + $"which does not implement {nameof(IEventListener)}.");
    }
}
