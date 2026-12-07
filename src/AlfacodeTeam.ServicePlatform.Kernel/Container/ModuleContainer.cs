using System;
using System.Collections.Generic;
using AlfacodeTeam.ServicePlatform.Exceptions;

namespace AlfacodeTeam.ServicePlatform.Container;

/// <summary>
/// The per-action, per-module scoped container. Scope isolation is enforced here,
/// at runtime.
/// </summary>
/// <remarks>
/// <para>
/// HOW ISOLATION WORKS. Every binding records the module scope that registered
/// it. <see cref="BindInternal(Type, Func{IResolver, object})"/> marks a binding
/// internal; resolving one from any other scope throws
/// <see cref="ScopeViolationException"/>. While a binding is being built, its
/// owning scope is pushed onto the resolution context, so its own dependencies
/// resolve as that module and can reach its internals — and nothing else can.
/// </para>
/// <para>
/// This is what makes the Five Access Rules real. A repository bound with
/// <c>BindInternal</c> is unreachable from another module no matter what it
/// imports, so "use the published contract" stops being advice a reviewer has to
/// give.
/// </para>
/// <para>
/// LIFETIME. One container per action, discarded when the action completes. A
/// <c>Shared</c> binding here is shared for the length of ONE action, which is
/// the distinction that makes it safe to put the identity and the transaction
/// manager in a container at all.
/// </para>
/// <para>
/// NO GLOBAL SINGLETON — and in a desktop process this matters more than on a
/// server. A static accessor to a per-action container would hand the window
/// opened at 9am the identity resolved at 9am for the rest of the day. Receive
/// the container in <c>IModule.Register</c>, or read it off the action request.
/// </para>
/// </remarks>
public sealed class ModuleContainer : Container
{
    /// <summary>
    /// Who registered each contract, and whether it is internal to them.
    /// </summary>
    /// <remarks>
    /// ONE TABLE, NOT TWO. These were a <c>Dictionary&lt;Type, string&gt;</c> and a
    /// <c>Dictionary&lt;Type, bool&gt;</c> written in lockstep at every registration
    /// and read in lockstep on the isolation check — two allocations, two hashes of
    /// the same key, and two places for an entry to go missing from. Both facts
    /// describe one binding, so they are one value.
    /// </remarks>
    private readonly Dictionary<Type, ScopeMark> _marks = new(16);

    /// <summary>The scope currently registering. Set by the loader before each module's Register().</summary>
    private string _scope = string.Empty;

    private bool _scopeDisposed;

    // concurrencyLevel 1: this container belongs to ONE action. Concurrent
    // resolution within that action still works — a handler may fan out with
    // Task.WhenAll — it simply shares one lock to do it, instead of allocating
    // ProcessorCount lock objects per table per action. See Container's ctor.
    public ModuleContainer(CoreContainer core)
        : base(concurrencyLevel: 1, capacity: 7)
    {
        ArgumentNullException.ThrowIfNull(core);
        Core = core;
    }

    /// <summary>Who owns a binding, and whether they keep it to themselves.</summary>
    private readonly struct ScopeMark(string scope, bool isInternal)
    {
        public readonly string Scope = scope;
        public readonly bool Internal = isInternal;
    }

    /// <summary>The application-lifetime container this one delegates ports to.</summary>
    public CoreContainer Core { get; }

    /// <summary>The module scope currently registering bindings.</summary>
    public string CurrentScope => _scope;

    // ── Registration ─────────────────────────────────────────────────────────

    /// <summary>
    /// Set the scope that subsequent registrations belong to. Called by the
    /// loader before each module's <c>Register()</c>.
    /// </summary>
    public void SetScope(string scope) => _scope = scope ?? string.Empty;

    /// <inheritdoc />
    public override void Bind(Type abstractType, Func<IResolver, object> factory, bool shared = false)
    {
        ArgumentNullException.ThrowIfNull(abstractType);

        _marks[abstractType] = new ScopeMark(_scope, isInternal: false);
        base.Bind(abstractType, factory, shared);
    }

    /// <inheritdoc />
    public override void Instance(Type abstractType, object instance)
    {
        ArgumentNullException.ThrowIfNull(abstractType);

        _marks[abstractType] = new ScopeMark(_scope, isInternal: false);
        base.Instance(abstractType, instance);
    }

    /// <summary>
    /// Bind a binding that ONLY this module may resolve. Shared for the action.
    /// </summary>
    /// <remarks>
    /// Use it for repositories, gateways, hydrators, mappers — everything that is
    /// how this module does its job rather than what it offers. Resolving one from
    /// another scope throws <see cref="ScopeViolationException"/>, and the message
    /// points at the published contract instead.
    /// </remarks>
    public void BindInternal(Type abstractType, Func<IResolver, object> factory)
    {
        ArgumentNullException.ThrowIfNull(abstractType);
        ArgumentNullException.ThrowIfNull(factory);

        _marks[abstractType] = new ScopeMark(_scope, isInternal: true);
        base.Bind(abstractType, factory, shared: true);
    }

    /// <summary>Bind a binding that ONLY this module may resolve.</summary>
    public void BindInternal<TAbstract>(Func<IResolver, TAbstract> factory)
        where TAbstract : notnull
    {
        ArgumentNullException.ThrowIfNull(factory);
        BindInternal(typeof(TAbstract), resolver => factory(resolver));
    }

    /// <summary>
    /// Bind a concrete internal type, autowired. The common case for a repository.
    /// </summary>
    /// <remarks>
    /// <c>Build</c>, not <c>Make</c>: the abstract and the concrete are the same
    /// type here, so resolving through the binding would re-enter this very
    /// binding and recurse. See <see cref="IResolver.Build"/>.
    /// </remarks>
    public void BindInternal<TConcrete>()
        where TConcrete : class =>
        BindInternal(typeof(TConcrete), resolver => resolver.Build(typeof(TConcrete)));

    // ── Resolution ───────────────────────────────────────────────────────────

    /// <inheritdoc />
    protected internal override object Resolve(Type abstractType, ResolutionContext context)
    {
        ArgumentNullException.ThrowIfNull(abstractType);
        ArgumentNullException.ThrowIfNull(context);

        var caller = context.CallerScope;

        // 1. Scope isolation. Checked FIRST, before anything is built, so a
        //    violation is reported as a violation rather than as whatever the
        //    construction attempt happens to fail with.
        // ONE lookup now answers both questions the next two steps ask: who owns
        // this contract, and do they keep it to themselves.
        var known = _marks.TryGetValue(abstractType, out var mark);

        if (known && mark.Internal)
        {
            var owner = mark.Scope;

            if (!string.Equals(caller, owner, StringComparison.Ordinal))
            {
                throw new ScopeViolationException(
                    $"Cannot resolve internal {Describe(abstractType)} from scope "
                    + $"[{(caller.Length == 0 ? "kernel" : caller)}].\n"
                    + $"It is internal to [{(owner.Length == 0 ? "kernel" : owner)}].\n"
                    + "A module's internals are not an API. Inject that module's published contract from "
                    + "its Api/Contracts/ folder instead, and declare its domain in this module's "
                    + "requires[] in module.json.");
            }
        }

        // 2. A module-registered binding. Push its owning scope while it builds,
        //    so its own dependencies resolve as that module and reach its
        //    internals. This is what lets a service be public and its repository
        //    internal at the same time.
        if (known)
        {
            context.PushScope(mark.Scope);
            try
            {
                if (TryResolveLocal(abstractType, context, out var resolved))
                {
                    return resolved!;
                }
            }
            finally
            {
                context.PopScope();
            }
        }

        // 3. Ports and shared kernel services live in the application-lifetime
        //    container. A FRESH resolution deliberately: the core container has
        //    no module scopes, and carrying this action's scope into it would
        //    mean nothing there.
        if (Core.Has(abstractType))
        {
            return Core.Make(abstractType);
        }

        // 4. Autowire a concrete class, still within the current scope — which is
        //    how a controller resolved with MakeInScope reaches its own module's
        //    internal bindings.
        if (IsConstructible(abstractType))
        {
            return BuildConcrete(abstractType, context);
        }

        throw new EntryNotFoundException(
            $"Nothing is bound for {Describe(abstractType)} in scope "
            + $"[{(caller.Length == 0 ? "kernel" : caller)}], and it cannot be constructed directly.\n"
            + "Three things cause this:\n"
            + "  1. the publishing module never bound it — add it to that module's Register();\n"
            + "  2. this module did not ask for the publishing module — add its solves domain to "
            + "requires[] in module.json, or to the action's own requires[];\n"
            + "  3. it is an application-lifetime port — bind it in "
            + "Kernel.Configure().WithPorts(...).",
            abstractType);
    }

    /// <summary>
    /// Resolve on behalf of an explicit module scope.
    /// </summary>
    /// <remarks>
    /// Used by the execute stage to build a controller as its owning module, so
    /// the controller can reach its own module's internal bindings while nothing
    /// else can. This is the ONLY sanctioned way to enter a scope from outside it,
    /// and the scope it is given comes from the compiled action manifest — not
    /// from anything a caller can choose at runtime.
    /// </remarks>
    public object MakeInScope(Type abstractType, string scope)
    {
        ArgumentNullException.ThrowIfNull(abstractType);
        return Resolve(abstractType, new ResolutionContext(scope ?? string.Empty));
    }

    /// <summary>Resolve on behalf of an explicit module scope.</summary>
    public T MakeInScope<T>(string scope) where T : notnull => (T)MakeInScope(typeof(T), scope);

    /// <inheritdoc />
    public override bool Has(Type abstractType)
    {
        ArgumentNullException.ThrowIfNull(abstractType);
        return _marks.ContainsKey(abstractType) || Core.Has(abstractType);
    }

    /// <summary>
    /// Is this contract internal to a module, and which one?
    /// </summary>
    /// <remarks>Used by tests and by diagnostics; never needed by application code.</remarks>
    public bool IsInternal(Type abstractType, out string owningScope)
    {
        if (!_marks.TryGetValue(abstractType, out var mark))
        {
            owningScope = string.Empty;
            return false;
        }

        owningScope = mark.Scope;
        return mark.Internal;
    }

    // ── Teardown ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Release everything this action's container built. Called once, by
    /// <c>LoadStage</c>, when the action that owns it finishes.
    /// </summary>
    /// <returns>
    /// The failures thrown out of <c>Dispose</c>, or <c>null</c> on a clean
    /// teardown. It does not throw them itself: the caller knows whether the action
    /// was already failing, and a teardown fault must not replace the fault that
    /// caused the teardown.
    /// </returns>
    /// <remarks>
    /// <para>
    /// IDEMPOTENT. A second call is a no-op and returns <c>null</c>, so a host that
    /// loads a container outside the pipeline can dispose it without having to know
    /// whether the pipeline already did.
    /// </para>
    /// <para>
    /// Ports are NOT touched. They live in the <see cref="Core"/> container, which
    /// resolves them itself and releases them at kernel shutdown — a per-action
    /// teardown that disposed the shared database adapter would close the connection
    /// the rest of the application is using.
    /// </para>
    /// </remarks>
    public ValueTask<List<Exception>?> DisposeScopeAsync()
    {
        lock (SyncRoot)
        {
            if (_scopeDisposed)
            {
                return new ValueTask<List<Exception>?>((List<Exception>?)null);
            }

            _scopeDisposed = true;
        }

        return DisposeTrackedAsync();
    }

    /// <summary>
    /// Return the container to a blank state.
    /// </summary>
    /// <remarks>
    /// The kernel builds a fresh container per action, so this is not required in
    /// normal use — it exists for a host that POOLS containers to avoid the
    /// allocation, which a desktop application running a long list of actions may
    /// reasonably want to do. A pooled container that is not reset carries the
    /// previous action's identity into the next one.
    /// </remarks>
    public void Reset()
    {
        ClearAll();
        _marks.Clear();
        _scope = string.Empty;
        _scopeDisposed = false;
    }
}
