using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using AlfacodeTeam.ServicePlatform.Exceptions;

namespace AlfacodeTeam.ServicePlatform.Container;

/// <summary>
/// The reflection-autowiring DI engine both kernel containers are built on — the
/// replacement for the PHP kernel's <c>phpshots/bind-it</c> package.
/// </summary>
/// <remarks>
/// <para>
/// WHAT IT DOES: explicit bindings (factory, type-to-type, pre-built instance),
/// shared and transient lifetimes, constructor autowiring with cycle detection,
/// and defaulting of OPTIONAL constructor parameters whose own type is unbound.
/// </para>
/// <para>
/// WHAT IT DELIBERATELY DOES NOT DO, because every one of these is a way for the
/// contents of a container to stop being readable from the registration code:
/// </para>
/// <list type="bullet">
/// <item><description>
/// No assembly scanning or convention registration. Modules declare what they
/// bind in <c>Register()</c>; the kernel declares what it reads in
/// <c>module.json</c>. Nothing is discovered.
/// </description></item>
/// <item><description>
/// No property or field injection. A dependency arrives through the constructor,
/// so a type's requirements are its signature and cannot be half-satisfied.
/// </description></item>
/// <item><description>
/// No decorators (<c>extend</c>). The PHP container has them and the kernel never
/// uses them; carrying the feature would mean carrying "was this instance already
/// decorated?" through every lifetime path.
/// </description></item>
/// <item><description>
/// No string keys. A binding is keyed by TYPE, so a typo is a compile error. The
/// PHP kernel's one string-keyed binding (<c>client.ip</c>) has no desktop
/// counterpart; carry per-action values on the action request instead.
/// </description></item>
/// <item><description>
/// No open-generic registration. Bind the closed type you need.
/// </description></item>
/// </list>
/// <para>
/// THREAD SAFETY. Bindings are written during registration and read thereafter,
/// which is the only pattern the kernel uses: a <see cref="CoreContainer"/> is
/// frozen before the first action runs, and a <see cref="ModuleContainer"/> is
/// fully registered before the action that owns it begins. Resolved shared
/// instances live in a <see cref="ConcurrentDictionary{TKey, TValue}"/> and are
/// created under a lock, so concurrent resolution of one singleton builds it
/// once. Registering while another thread resolves is not supported, and
/// <see cref="CoreContainer.Freeze"/> exists to prevent it.
/// </para>
/// </remarks>
public abstract class Container : IResolver
{
    /// <summary>
    /// Guards subclass lifecycle state (the freeze flag). NOT held while a
    /// factory runs — see <see cref="_creationGates"/>.
    /// </summary>
    protected readonly object SyncRoot = new();

    private readonly ConcurrentDictionary<Type, Binding> _bindings;
    private readonly ConcurrentDictionary<Type, object> _instances;

    /// <summary>
    /// Everything this container CONSTRUCTED that needs disposing, in construction
    /// order. <c>null</c> until the first disposable is built.
    /// </summary>
    /// <remarks>
    /// <para>
    /// CONSTRUCTED, not stored. An object handed to <see cref="Instance(Type, object)"/>
    /// arrived already built and belongs to whoever built it — disposing it here
    /// would let a container tear down an object its caller still holds. Everything
    /// the container itself created, shared or transient, is this container's to
    /// release.
    /// </para>
    /// <para>
    /// WHY IT HAD TO EXIST. Nothing in the kernel disposed anything: a per-action
    /// container was created, resolved from, and dropped, so any disposable a module
    /// bound per action survived until a finaliser ran — if it had one. In a desktop
    /// app that is a slow leak; in the server surface it is a file handle or a socket
    /// per request in a process meant to stay up for weeks.
    /// </para>
    /// </remarks>
    private List<object>? _tracked;

    /// <summary>The default engine sizing: one container for the life of the process.</summary>
    protected Container()
        : this(concurrencyLevel: Environment.ProcessorCount, capacity: 31)
    {
    }

    /// <summary>
    /// Size the engine's tables for how this container will actually be used.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A <see cref="ConcurrentDictionary{TKey, TValue}"/> allocates an array of lock
    /// objects at <c>concurrencyLevel</c> — by default <see cref="Environment.ProcessorCount"/>,
    /// so on a 16-core machine three tables cost 48 lock objects plus their arrays.
    /// For a <see cref="CoreContainer"/>, built once and read by every thread for the
    /// life of the process, that is the right trade. For a
    /// <see cref="ModuleContainer"/>, built and discarded per action, it is 48
    /// objects of pure overhead per action.
    /// </para>
    /// <para>
    /// A per-action container passes 1, which keeps the type's full correctness —
    /// concurrent resolution from one action still works, as it must for a handler
    /// that fans out with <c>Task.WhenAll</c> — and pays a single lock for it.
    /// </para>
    /// </remarks>
    protected Container(int concurrencyLevel, int capacity)
    {
        _bindings = new ConcurrentDictionary<Type, Binding>(concurrencyLevel, capacity);
        _instances = new ConcurrentDictionary<Type, object>(concurrencyLevel, capacity);
        _concurrencyLevel = concurrencyLevel;
    }

    private readonly int _concurrencyLevel;

    /// <summary>
    /// One lock object per contract, used to build a shared instance exactly once.
    /// </summary>
    /// <remarks>
    /// PER TYPE, NOT ONE GLOBAL LOCK, and the difference matters twice over.
    /// A single lock held while a factory runs serialises ALL shared construction
    /// in the process — so an application starting up builds its object graph one
    /// object at a time however many threads are available. Worse, it holds a
    /// process-wide lock across arbitrary user code: a factory that waits on
    /// another thread which then needs any singleton deadlocks the application,
    /// and on the desktop that is a window that never appears.
    /// <para>
    /// A per-contract gate narrows both: contention is limited to callers racing
    /// for the SAME contract, and the only remaining deadlock is two singleton
    /// factories waiting on each other across two threads — which is a genuine
    /// dependency cycle, and the one on a single thread is caught by
    /// <see cref="ResolutionContext.PushBuilding"/>.
    /// </para>
    /// </remarks>
    private ConcurrentDictionary<Type, object>? _creationGates;

    // ── Registration ─────────────────────────────────────────────────────────

    /// <summary>Bind a factory.</summary>
    public virtual void Bind(Type abstractType, Func<IResolver, object> factory, bool shared = false)
    {
        ArgumentNullException.ThrowIfNull(abstractType);
        ArgumentNullException.ThrowIfNull(factory);

        _bindings[abstractType] = new Binding(factory, shared);

        // A rebind must invalidate anything already built from the old
        // registration, or the container keeps serving an instance that no
        // registration describes any more.
        _instances.TryRemove(abstractType, out _);
    }

    /// <summary>Bind a factory for <typeparamref name="TAbstract"/>.</summary>
    public void Bind<TAbstract>(Func<IResolver, TAbstract> factory, bool shared = false)
        where TAbstract : notnull
    {
        ArgumentNullException.ThrowIfNull(factory);
        Bind(typeof(TAbstract), resolver => factory(resolver), shared);
    }

    /// <summary>Bind a contract to a concrete implementation, autowired.</summary>
    public void Bind(Type abstractType, Type concreteType, bool shared = false)
    {
        ArgumentNullException.ThrowIfNull(abstractType);
        ArgumentNullException.ThrowIfNull(concreteType);

        if (!abstractType.IsAssignableFrom(concreteType))
        {
            throw new BindingResolutionException(
                $"Cannot bind {Describe(abstractType)} to {Describe(concreteType)}: "
                + "the concrete type does not implement or extend the contract.");
        }

        // Build() rather than Make(): a binding that names an implementation
        // constructs THAT implementation. Make() would re-enter resolution, which
        // loops forever whenever the abstract and the concrete are the same type
        // and silently reaches a different implementation whenever the concrete
        // type is itself bound. The parameters of the constructor still resolve
        // normally, through the resolver, so scope and the cycle chain carry
        // across the indirection.
        Bind(abstractType, resolver => resolver.Build(concreteType), shared);
    }

    /// <summary>Bind a contract to a concrete implementation, autowired.</summary>
    public void Bind<TAbstract, TConcrete>(bool shared = false)
        where TConcrete : class, TAbstract =>
        Bind(typeof(TAbstract), typeof(TConcrete), shared);

    /// <summary>Bind a factory whose result is built once and reused.</summary>
    public void Singleton(Type abstractType, Func<IResolver, object> factory) =>
        Bind(abstractType, factory, shared: true);

    /// <summary>Bind a factory whose result is built once and reused.</summary>
    public void Singleton<TAbstract>(Func<IResolver, TAbstract> factory)
        where TAbstract : notnull =>
        Bind(factory, shared: true);

    /// <summary>Bind a contract to a concrete implementation, built once and reused.</summary>
    public void Singleton<TAbstract, TConcrete>()
        where TConcrete : class, TAbstract =>
        Bind(typeof(TAbstract), typeof(TConcrete), shared: true);

    /// <summary>Store a pre-built object. Used for port adapters and kernel services.</summary>
    public virtual void Instance(Type abstractType, object instance)
    {
        ArgumentNullException.ThrowIfNull(abstractType);
        ArgumentNullException.ThrowIfNull(instance);

        if (!abstractType.IsInstanceOfType(instance))
        {
            throw new BindingResolutionException(
                $"Cannot store a {instance.GetType().FullName} as {Describe(abstractType)}: "
                + "it is not an instance of that type.");
        }

        _instances[abstractType] = instance;

        // Drop any factory for the same contract: the explicit instance is the
        // caller's final word, and leaving the factory behind would make which one
        // wins depend on resolution order.
        _bindings.TryRemove(abstractType, out _);
    }

    /// <summary>Store a pre-built object as <typeparamref name="TAbstract"/>.</summary>
    public void Instance<TAbstract>(TAbstract instance)
        where TAbstract : notnull =>
        Instance(typeof(TAbstract), instance);

    // ── Resolution ───────────────────────────────────────────────────────────

    /// <inheritdoc />
    public object Make(Type abstractType)
    {
        ArgumentNullException.ThrowIfNull(abstractType);
        return Resolve(abstractType, new ResolutionContext());
    }

    /// <inheritdoc />
    public T Make<T>() where T : notnull => (T)Make(typeof(T));

    /// <inheritdoc />
    public virtual bool Has(Type abstractType)
    {
        ArgumentNullException.ThrowIfNull(abstractType);

        return _instances.ContainsKey(abstractType) || _bindings.ContainsKey(abstractType);
    }

    /// <inheritdoc />
    public bool Has<T>() => Has(typeof(T));

    /// <summary>
    /// Resolve within an existing resolution. Overridden by
    /// <see cref="ModuleContainer"/> to layer the GDA scope rules on top.
    /// </summary>
    protected internal virtual object Resolve(Type abstractType, ResolutionContext context)
    {
        if (TryResolveLocal(abstractType, context, out var resolved))
        {
            return resolved!;
        }

        if (IsConstructible(abstractType))
        {
            return BuildConcrete(abstractType, context);
        }

        throw new EntryNotFoundException(
            $"No binding found for {Describe(abstractType)}, and it cannot be constructed directly."
            + ChainSuffix(context)
            + "\nBind it in the module's Register(ModuleContainer) — or, for an application-lifetime "
            + "port adapter, in Kernel.Configure().WithPorts(...).",
            abstractType);
    }

    /// <summary>
    /// Resolve from THIS container's own registrations only: a stored instance or
    /// a declared binding. Returns <c>false</c> without throwing when neither
    /// exists, so a subclass can delegate elsewhere.
    /// </summary>
    protected bool TryResolveLocal(Type abstractType, ResolutionContext context, out object? resolved)
    {
        if (_instances.TryGetValue(abstractType, out var existing))
        {
            resolved = existing;
            return true;
        }

        if (!_bindings.TryGetValue(abstractType, out var binding))
        {
            resolved = null;
            return false;
        }

        if (!binding.Shared)
        {
            resolved = InvokeFactory(abstractType, binding, context);
            return true;
        }

        // Double-checked, against a gate that belongs to THIS contract only: the
        // fast path above serves the common case with no lock at all, and the gate
        // makes sure a contended singleton is built exactly once without
        // serialising every other construction in the process.
        //
        // The gate TABLE is created on first use. A per-action container whose
        // bindings are all transient — or which resolves each shared binding once,
        // which is the normal case — never allocates it at all.
        var gates = _creationGates
            ?? Interlocked.CompareExchange(
                ref _creationGates,
                new ConcurrentDictionary<Type, object>(_concurrencyLevel, 7),
                null)
            ?? _creationGates;

        var gate = gates.GetOrAdd(abstractType, static _ => new object());

        lock (gate)
        {
            if (_instances.TryGetValue(abstractType, out existing))
            {
                resolved = existing;
                return true;
            }

            var built = InvokeFactory(abstractType, binding, context);
            _instances[abstractType] = built;
            resolved = built;
            return true;
        }
    }

    /// <summary>
    /// Record an object this container built, if releasing it is this container's
    /// responsibility.
    /// </summary>
    private void Track(object instance)
    {
        if (instance is not (IDisposable or IAsyncDisposable))
        {
            return;
        }

        lock (SyncRoot)
        {
            var tracked = _tracked ??= new List<object>(4);

            // DEDUPED BY REFERENCE, and it is not a theoretical case: a type-to-type
            // binding is a factory that calls IResolver.Build, so one object reaches
            // Track twice — once from BuildConcrete and once from the factory
            // wrapper around it. Disposing the same object twice is an
            // ObjectDisposedException at best and a double release of a native
            // handle at worst.
            //
            // Scanned from the END because that is where the duplicate always is:
            // the two Track calls for one object are adjacent, so the common case
            // compares once. The list only ever holds disposables, so it is short.
            for (var i = tracked.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(tracked[i], instance))
                {
                    return;
                }
            }

            tracked.Add(instance);
        }
    }

    /// <summary>
    /// Dispose everything this container built, in reverse construction order.
    /// </summary>
    /// <remarks>
    /// <para>
    /// REVERSE ORDER, because construction order is dependency order: a repository
    /// is built before the service that holds it, so the service is released first
    /// and can still use the repository while it shuts down.
    /// </para>
    /// <para>
    /// <see cref="IAsyncDisposable"/> is preferred where a type offers both.
    /// Disposing a connection or a stream synchronously is the blocking call that
    /// async disposal exists to avoid, and the surfaces most likely to be bound per
    /// action — a database handle, a socket, a file — are exactly those.
    /// </para>
    /// <para>
    /// EVERY FAILURE IS COLLECTED, AND NONE OF THEM STOPS THE SWEEP. A type that
    /// throws from Dispose must not strand the handles behind it in the list, and it
    /// must not be the only thing the caller hears about either — the returned list
    /// is empty on a clean teardown and the caller decides what a non-empty one
    /// means. See <c>LoadStage</c>, where that decision is "report it unless the
    /// action was already failing".
    /// </para>
    /// </remarks>
    protected async ValueTask<List<Exception>?> DisposeTrackedAsync()
    {
        List<object>? tracked;

        lock (SyncRoot)
        {
            tracked = _tracked;
            _tracked = null;
        }

        if (tracked is null || tracked.Count == 0)
        {
            return null;
        }

        List<Exception>? failures = null;

        for (var i = tracked.Count - 1; i >= 0; i--)
        {
            try
            {
                switch (tracked[i])
                {
                    case IAsyncDisposable asyncDisposable:
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                        break;

                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                }
            }
            catch (Exception e)
            {
                (failures ??= new List<Exception>(1)).Add(e);
            }
        }

        return failures;
    }

    /// <summary>Run a binding's factory, reporting failures with the resolution chain.</summary>
    private object InvokeFactory(Type abstractType, Binding binding, ResolutionContext context)
    {
        // Resolving phase, NOT building. A binding's factory very often
        // constructs the same type it is bound for — which is exactly what
        // BindInternal<TConcrete>() does — so marking both the same way turns the
        // framework's most common registration into a false cycle.
        context.PushResolving(abstractType);
        try
        {
            var produced = binding.Factory(new ScopedResolver(this, context));

            if (produced is null)
            {
                throw new BindingResolutionException(
                    $"The factory bound for {Describe(abstractType)} returned null."
                    + ChainSuffix(context)
                    + "\nA factory must return an instance. If the dependency is genuinely optional, "
                    + "declare the constructor parameter with a default (IThing? thing = null) and leave "
                    + "it unbound instead.");
            }

            // Tracked here rather than at each call site, so a factory's result is
            // recorded exactly once however it was reached — and BEFORE the type
            // check below, because an object that HAS been created still needs
            // releasing even when it turns out to be the wrong type to return.
            Track(produced);

            if (!abstractType.IsInstanceOfType(produced))
            {
                throw new BindingResolutionException(
                    $"The factory bound for {Describe(abstractType)} returned a "
                    + $"{produced.GetType().FullName}, which is not a {Describe(abstractType)}."
                    + ChainSuffix(context));
            }

            return produced;
        }
        finally
        {
            context.Pop();
        }
    }

    /// <summary>Build a concrete type by autowiring its constructor.</summary>
    protected object BuildConcrete(Type concreteType, ResolutionContext context)
    {
        context.PushBuilding(concreteType);
        try
        {
            // The plan is derived once per TYPE for the life of the process, not once
            // per construction. See ConstructorPlan for what that removes from this
            // path — it was the largest repeated cost in the container, and a
            // per-action container meant nothing ever amortised it.
            var plan = ConstructorPlan.For(concreteType);

            if (plan.Failure is not null)
            {
                throw new BindingResolutionException(plan.Failure + ChainSuffix(context));
            }

            var count = plan.ParameterTypes.Length;
            object built;

            if (count == 0)
            {
                built = Invoke(plan, default, concreteType, context);
            }
            else
            {
                var arguments = new object?[count];
                for (var i = 0; i < count; i++)
                {
                    arguments[i] = ResolveParameter(plan, i, concreteType, context);
                }

                built = Invoke(plan, arguments, concreteType, context);
            }

            // An autowired object was created BY this container, so releasing it is
            // this container's job. A factory's result is tracked in InvokeFactory;
            // a type-to-type binding reaches here through IResolver.Build, so it is
            // tracked exactly once, there.
            Track(built);
            return built;
        }
        finally
        {
            context.Pop();
        }
    }

    private object? ResolveParameter(ConstructorPlan plan, int index, Type owner, ResolutionContext context)
    {
        var parameterType = plan.ParameterTypes[index];
        var hasDefault = plan.HasDefault[index];

        // Anything EXPLICITLY bound wins over every heuristic below — including a
        // type the container could never autowire, such as a deliberately bound
        // options record or a bound string.
        if (Has(parameterType))
        {
            return Resolve(parameterType, context);
        }

        if (!IsConstructible(parameterType))
        {
            if (hasDefault)
            {
                return plan.Defaults[index];
            }

            var parameter = plan.Parameters[index];

            if (parameterType.IsInterface || parameterType.IsAbstract)
            {
                throw new EntryNotFoundException(
                    $"Nothing is bound for {Describe(parameterType)}, required by parameter "
                    + $"'{parameter.Name}' of {Describe(owner)}."
                    + ChainSuffix(context)
                    + $"\nBind {Describe(parameterType)} in the publishing module's Register(), add that "
                    + "module's domain to this module's requires[] in module.json, or give the parameter a "
                    + "default value to make it optional.",
                    parameterType);
            }

            throw new BindingResolutionException(
                $"Cannot resolve parameter '{parameter.Name}' of type {Describe(parameterType)} "
                + $"while building {Describe(owner)}: nothing is bound for it, and primitives, strings, "
                + "enums, arrays and delegates are never autowired."
                + ChainSuffix(context)
                + $"\nEither bind {Describe(parameterType)} explicitly, or give the parameter a default "
                + "value so it becomes optional.");
        }

        try
        {
            return Resolve(parameterType, context);
        }
        catch (EntryNotFoundException missing)
            when (hasDefault && missing.MissingType == parameterType)
        {
            // HONOUR THE DEFAULT. The PHP kernel had to add this back explicitly:
            // `IThing? thing = null` is the idiomatic way to declare an optional
            // collaborator, and without this branch it threw whenever the module
            // publishing IThing was not in this action's dependency graph — which
            // is most of the time, by design.
            //
            // THE `MissingType` TEST IS THE WHOLE POINT. Catching any
            // EntryNotFoundException from this subtree would also swallow a
            // genuine gap three levels down and substitute null for a dependency
            // the author declared — a feature that then quietly does nothing,
            // with no failure anywhere to explain it. Only the parameter's OWN
            // type being unbound means "optional, and absent".
            return plan.Defaults[index];
        }
    }

    private object Invoke(ConstructorPlan plan, Span<object?> arguments, Type concreteType, ResolutionContext context)
    {
        try
        {
            return plan.Invoker!.Invoke(arguments);
        }
        catch (Exception e)
        {
            // TWO SHAPES, because the exception can arrive either way. A
            // ConstructorInvoker propagates the constructor's exception directly;
            // ConstructorInfo.Invoke wraps it in a TargetInvocationException, and a
            // wrapper can still reach here from a nested construction. Unwrap one if
            // present, then treat both the same.
            // The `!` is the pattern's own guarantee restated for the compiler: the
            // `{ InnerException: not null }` test is what makes this branch reachable,
            // but that fact is not carried into the property access on the captured
            // variable, so without it every use of `inner` below is a CS8602. Unlike
            // the one in ClearAll, this warning really was only an annotation gap.
            var inner = e is TargetInvocationException { InnerException: not null } wrapper
                ? wrapper.InnerException!
                : e;

            // A first-party exception already says what went wrong and is already
            // mapped to an outcome by ErrorStage. Rethrowing it untouched keeps
            // both, where wrapping would bury a DomainException inside a container
            // failure and report a rejected value as a wiring bug.
            if (inner is FrameworkException)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
            }

            // Cancellation is the user's decision, not a wiring fault, and it has to
            // stay an OperationCanceledException for every `catch (OperationCanceled)`
            // above this frame to keep working.
            if (inner is OperationCanceledException)
            {
                ExceptionDispatchInfo.Capture(inner).Throw();
            }

            throw new BindingResolutionException(
                $"The constructor of {Describe(concreteType)} threw {inner.GetType().Name}: {inner.Message}"
                + ChainSuffix(context),
                inner);
        }
    }

    /// <summary>Can the container build this type without a binding?</summary>
    protected static bool IsConstructible(Type type) =>
        type.IsClass
        && !type.IsAbstract
        && !type.IsGenericTypeDefinition
        && type != typeof(string)
        && !type.IsArray
        && !typeof(Delegate).IsAssignableFrom(type);

    /// <summary>Remove every binding and built instance. Used by per-action teardown.</summary>
    protected void ClearAll()
    {
        _bindings.Clear();
        _instances.Clear();

        // NULL-CONDITIONAL, BECAUSE THE TABLE IS GENUINELY OFTEN NULL. It is created
        // on first use by the shared-binding path, and the comment there says so:
        // "a per-action container whose bindings are all transient ... never
        // allocates it at all". Dereferencing it unconditionally threw
        // NullReferenceException out of ModuleContainer.Reset() for any container
        // that had not built a contended singleton — including a brand-new one,
        // which is the first thing a host that pools containers does.
        //
        // The compiler reported it (CS8602) and it read as a nullability-annotation
        // quibble. It was not: proved by calling Reset() on a fresh container and
        // watching it throw. ContainerTests pins it.
        _creationGates?.Clear();
    }

    /// <summary>A type as it should appear in an error message.</summary>
    protected static string Describe(Type type) => type.FullName ?? type.Name;

    private static string ChainSuffix(ResolutionContext context) =>
        context.Depth == 0 ? string.Empty : "\n  Resolving: " + context.DescribeChain();

    // ── IResolver plumbing ───────────────────────────────────────────────────

    /// <summary>
    /// A resolver bound to one in-flight resolution, so a factory's nested
    /// <c>Make()</c> inherits the module scope and the cycle-detection chain.
    /// </summary>
    private sealed class ScopedResolver(Container container, ResolutionContext context) : IResolver
    {
        public object Make(Type abstractType)
        {
            ArgumentNullException.ThrowIfNull(abstractType);
            return container.Resolve(abstractType, context);
        }

        public T Make<T>() where T : notnull => (T)Make(typeof(T));

        public bool Has(Type abstractType) => container.Has(abstractType);

        public bool Has<T>() => container.Has(typeof(T));

        public object Build(Type concreteType)
        {
            ArgumentNullException.ThrowIfNull(concreteType);

            if (!IsConstructible(concreteType))
            {
                throw new BindingResolutionException(
                    $"{Describe(concreteType)} cannot be constructed directly: it is an interface, an "
                    + "abstract class, an open generic, a delegate, an array or a string. "
                    + "Bind a factory for it instead.");
            }

            return container.BuildConcrete(concreteType, context);
        }
    }

    // ── Top-level IResolver surface ──────────────────────────────────────────
    // The container is itself an IResolver, for a caller that holds one directly
    // (a test, a host wiring a window). Each call starts a FRESH resolution at
    // kernel scope — which is correct for an outside caller and is exactly why a
    // factory is handed the ScopedResolver above instead.

    /// <inheritdoc />
    public object Build(Type concreteType)
    {
        ArgumentNullException.ThrowIfNull(concreteType);

        if (!IsConstructible(concreteType))
        {
            throw new BindingResolutionException(
                $"{Describe(concreteType)} cannot be constructed directly: it is an interface, an "
                + "abstract class, an open generic, a delegate, an array or a string. "
                + "Bind a factory for it instead.");
        }

        return BuildConcrete(concreteType, new ResolutionContext());
    }
}
