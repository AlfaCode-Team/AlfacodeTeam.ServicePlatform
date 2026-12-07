using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Contracts;
using AlfacodeTeam.ServicePlatform.Database;
using AlfacodeTeam.ServicePlatform.Events;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Ports;
using AlfacodeTeam.ServicePlatform.Security;

namespace AlfacodeTeam.ServicePlatform.Loading;

/// <summary>
/// Builds the per-action container and runs each needed module's
/// <see cref="IModule.Register"/> under its own scope.
/// </summary>
/// <remarks>
/// <para>
/// This is where "load only what is needed" becomes real. A fresh
/// <see cref="ModuleContainer"/> is created, the per-action kernel services are
/// bound into it, and then each module in the dependency graph registers its
/// bindings with the container's scope set to that module's domain — which is what
/// makes <c>BindInternal</c> isolation enforceable.
/// </para>
/// <para>
/// HOOKS AND SUBSCRIPTIONS ARE NOT WIRED HERE. They are registered once, during
/// materialization, so the pipeline and event tables are fixed and this method
/// stays as cheap as it can be. It runs on every single action.
/// </para>
/// <para>
/// PROVIDER INSTANCES ARE CACHED FOR THE PROCESS — exactly one per module type,
/// shared by <c>Boot()</c> and by every action's <c>Register()</c>. So a field on
/// a provider is PROCESS-LIFETIME state, and the rule is narrower than "a provider
/// must be stateless":
/// </para>
/// <list type="bullet">
/// <item><description>
/// PROCESS-LIFETIME, THREAD-SAFE state on a provider is legitimate — an in-memory
/// store standing in for a database, a compiled lookup table, a cache of
/// reflection results. It must be safe for concurrent access, because two actions
/// can run on two threads.
/// </description></item>
/// <item><description>
/// PER-ACTION state on a provider is a bug, and in a desktop process a lasting
/// one. An identity, a transaction, a unit of work or "the record currently being
/// edited" stored here is visible to the next action and to every other window,
/// for as long as the application is open. Those belong in the per-action
/// container, which is discarded when the action ends.
/// </description></item>
/// </list>
/// <para>
/// The PHP kernel constructs a SECOND set of providers for its boot pass, so the
/// distinction is invisible there: a field written in one pass is simply absent in
/// the other, and the symptom is a value that mysteriously fails to carry.
/// Sharing one instance makes the lifetime explicit instead.
/// </para>
/// </remarks>
public sealed class OnDemandLoader
{
    private readonly CoreContainer _core;
    private readonly IReadOnlyList<Type> _essentialModules;
    private readonly ConcurrentDictionary<Type, IModule> _providers = new();

    /// <param name="essentialModules">
    /// Modules registered into EVERY action's container, whatever the graph says.
    /// Use sparingly: each one is pure per-action cost. They are for per-action
    /// infrastructure that cannot be an application-lifetime port because it holds
    /// per-action state.
    /// </param>
    /// <param name="providers">
    /// Module instances the kernel has already built, pre-seeding the cache.
    /// </param>
    /// <remarks>
    /// Sharing the instances matters even though a module is stateless by
    /// contract. The PHP kernel constructs one set for <c>boot()</c> and a second
    /// for <c>register()</c>, so a module author who puts a field on their
    /// provider gets two objects and a value that silently fails to carry across —
    /// a contract violation whose symptom is the field simply being empty.
    /// Sharing the instance makes the mistake visible instead: the field is there,
    /// and the next action sees what the last one wrote, which is a bug somebody
    /// will actually find.
    /// </remarks>
    public OnDemandLoader(
        CoreContainer core,
        IReadOnlyList<Type>? essentialModules = null,
        IReadOnlyDictionary<Type, IModule>? providers = null)
    {
        ArgumentNullException.ThrowIfNull(core);
        _core = core;
        _essentialModules = essentialModules ?? Array.Empty<Type>();

        if (providers is null)
        {
            return;
        }

        foreach (var pair in providers)
        {
            _providers[pair.Key] = pair.Value;
        }
    }

    /// <summary>
    /// Build and populate the container for one action.
    /// </summary>
    public ModuleContainer Load(DependencyGraph graph, Identity identity)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(identity);

        var container = new ModuleContainer(_core);

        BindPerActionKernelServices(container, identity);
        RegisterModules(container, graph);

        // Back to kernel scope. A container left in a module's scope would attach
        // that module's name to anything bound later — by a filter stage, or by a
        // hook — and silently make it internal to a module that never heard of it.
        container.SetScope(string.Empty);

        return container;
    }

    private void BindPerActionKernelServices(ModuleContainer container, Identity identity)
    {
        // Kernel scope: public to every module, internal to none.
        container.SetScope(string.Empty);

        container.Instance(identity);
        container.Singleton<DomainEventCollector>(static _ => new DomainEventCollector());

        // The event bus, rebound so listeners resolve against THIS action's
        // container. The application-lifetime instance owns the subscriptions;
        // this view owns the lookup. Without it a listener whose dependencies a
        // module binds in Register() could never be constructed, and the event
        // would be dropped with only a log line to show for it.
        if (_core.Has<EventBus>())
        {
            var applicationBus = _core.Make<EventBus>();

            // The CONTAINER, not the factory's resolver. The resolver a factory
            // receives is a scope-aware view, and the bus needs the container
            // itself so it can resolve each listener in its own subscribing
            // module's scope — which is what lets a listener take its own
            // module's internal bindings.
            container.Singleton<EventBus>(_ => applicationBus.ForContainer(container));
        }

        // BOUND ONLY WHEN THERE IS A DATABASE, and the condition is load-bearing.
        //
        // The obvious shape — always bind it, and have the factory throw when no
        // IDatabasePort exists — looks equivalent and is not. Once the contract is
        // BOUND, `Has<TransactionManager>()` answers true, so the container takes
        // its "something is bound, resolve it" path and never reaches the branch
        // that honours an optional parameter's default. A service declaring
        // `TransactionManager? transactions = null` would therefore throw, in an
        // application with no database, with a message recommending exactly the
        // pattern that had just failed.
        //
        // Leaving it unbound makes both cases come out right: an optional
        // parameter receives null, and a required one gets "nothing is bound for
        // TransactionManager" from the container — which is true, and which the
        // container's own message already explains how to fix.
        if (_core.Has<IDatabasePort>())
        {
            container.Singleton<TransactionManager>(_ => new TransactionManager(_core.Make<IDatabasePort>()));
        }
    }

    private void RegisterModules(ModuleContainer container, DependencyGraph graph)
    {
        var registered = new HashSet<Type>();

        foreach (var entry in graph.Modules)
        {
            // A scope with no provider is the synthetic application scope: it
            // contributes a scope name and nothing to register, because an
            // application-declared action's controller autowires directly.
            if (entry.ModuleType is null)
            {
                continue;
            }

            var provider = ProviderFor(entry.ModuleType, entry.Domain);

            container.SetScope(entry.Domain);
            provider.Register(container);
            registered.Add(entry.ModuleType);
        }

        // Essential modules the graph did not already pull in. Registered under
        // their OWN solve domain, so internal-binding isolation still holds for
        // them — an essential module is not a privileged one.
        foreach (var moduleType in _essentialModules)
        {
            if (!registered.Add(moduleType))
            {
                continue;
            }

            var provider = ProviderFor(moduleType, moduleType.Name);
            container.SetScope(provider.Solves);
            provider.Register(container);
        }
    }

    private IModule ProviderFor(Type moduleType, string domain) =>
        _providers.GetOrAdd(moduleType, type =>
        {
            try
            {
                return (IModule)Activator.CreateInstance(type)!;
            }
            catch (Exception e)
            {
                throw new KernelException(
                    $"Could not construct the module provider {type.FullName} for domain [{domain}]: "
                    + $"{e.Message}\n"
                    + "A module provider must have a public parameterless constructor. It is constructed "
                    + "once for the process and must do no work — everything it needs is passed to "
                    + "Register() and Boot().",
                    layer: "kernel.loading",
                    context: new Dictionary<string, object?>(2)
                    {
                        ["domain"] = domain,
                        ["provider"] = type.FullName,
                    },
                    innerException: e);
            }
        });

    /// <summary>The essential module types, for diagnostics.</summary>
    public IReadOnlyList<Type> EssentialModules => _essentialModules.ToArray();
}
