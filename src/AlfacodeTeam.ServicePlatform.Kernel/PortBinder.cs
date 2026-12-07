using System;
using AlfacodeTeam.ServicePlatform.Container;

namespace AlfacodeTeam.ServicePlatform;

/// <summary>
/// Binds port adapters into the application-lifetime container.
/// </summary>
/// <remarks>
/// <para>
/// A narrow view over the container, offered to <c>WithPorts</c>. It can bind and
/// nothing else — no resolving, no reading, no registering per-action services —
/// because the bootstrap's job is to say which adapter implements which port, and
/// anything more it could do there would be something better done in a module.
/// </para>
/// <para>
/// THERE IS NO TRANSIENT OPTION, AND THAT IS THE POINT. Every binding here is a
/// LAZY SINGLETON: built on first use, then reused for the life of the process.
/// </para>
/// <para>
/// A transient port is a bug with a very quiet symptom, and the PHP side shipped
/// it: a database adapter bound per-resolution handed out a NEW CONNECTION each
/// time, so <c>BeginTransactionAsync</c> opened a transaction on one connection
/// and the writes that followed ran on others — outside it. Every write committed
/// individually, the rollback rolled back nothing, and the only evidence was
/// half-written data after a failure. Not offering the option is cheaper than
/// documenting it.
/// </para>
/// <para>
/// LAZY, so an application that never performs a database action never opens a
/// connection — which on the desktop is the difference between a window appearing
/// instantly and one that waits on a network share that is not there.
/// </para>
/// </remarks>
public sealed class PortBinder
{
    private readonly CoreContainer _core;

    internal PortBinder(CoreContainer core)
    {
        _core = core;
    }

    /// <summary>
    /// Bind a port to a factory. Built on first use, then reused.
    /// </summary>
    /// <remarks>
    /// The factory receives a resolver, so an adapter that needs another port — a
    /// storage adapter that logs, a cache that needs a clock — takes it as a
    /// constructor argument rather than constructing its own.
    /// </remarks>
    public PortBinder Bind<TPort>(Func<IResolver, TPort> factory)
        where TPort : notnull
    {
        ArgumentNullException.ThrowIfNull(factory);

        if (!typeof(TPort).IsInterface)
        {
            throw new ArgumentException(
                $"{typeof(TPort).FullName} is not an interface. A port is the CONTRACT the kernel "
                + "defines; binding a concrete type means every module that resolves it is coupled to "
                + "one adapter, which is the coupling ports exist to remove.",
                nameof(factory));
        }

        _core.Singleton(factory);
        return this;
    }

    /// <summary>
    /// Bind a port to an adapter that already exists.
    /// </summary>
    /// <remarks>
    /// Prefer <see cref="Bind{TPort}"/> for anything that opens a connection, a
    /// file or a window: an instance passed here is constructed before the kernel
    /// has validated the configuration, so an adapter that connects in its
    /// constructor will do so even when the boot is about to fail.
    /// </remarks>
    public PortBinder Use<TPort>(TPort adapter)
        where TPort : notnull
    {
        ArgumentNullException.ThrowIfNull(adapter);

        if (!typeof(TPort).IsInterface)
        {
            throw new ArgumentException(
                $"{typeof(TPort).FullName} is not an interface — see Bind<TPort>() for why a port must "
                + "be one.",
                nameof(adapter));
        }

        _core.Instance(adapter);
        return this;
    }

    /// <summary>Is something already bound for this port?</summary>
    /// <remarks>
    /// For a bootstrap that layers optional configuration — binding a real adapter
    /// only when an earlier step has not already installed a fake.
    /// </remarks>
    public bool Has<TPort>() => _core.Has<TPort>();
}
