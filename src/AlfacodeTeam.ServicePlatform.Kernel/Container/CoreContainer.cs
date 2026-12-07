using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace AlfacodeTeam.ServicePlatform.Container;

/// <summary>
/// The shared, application-lifetime container: port adapters and kernel services.
/// </summary>
/// <remarks>
/// <para>
/// WHAT BELONGS HERE: stateless, process-lifetime objects. Port adapters, the
/// compiled configuration, the event bus, the pipelines. Things that are the same
/// for every action from launch to exit.
/// </para>
/// <para>
/// WHAT DOES NOT: anything per-action. The <see cref="Security.Identity"/>, the
/// transaction manager, the domain-event collector, a module's own services.
/// Those live in a <see cref="ModuleContainer"/>, which is built fresh for each
/// action and thrown away after it.
/// </para>
/// <para>
/// THE DESKTOP STAKES ARE HIGHER THAN THE SERVER'S. Under PHP-FPM, state wrongly
/// left in an app-lifetime container is discarded when the process ends, which is
/// at the end of the request — the mistake is nearly invisible. A desktop
/// application is ONE process that runs for hours or days, so the same mistake
/// means the first user's identity, or the first tenant's database handle, is
/// still bound at 5pm. Freezing the container after wiring is what makes that a
/// crash at development time instead of a data leak in the field.
/// </para>
/// <para>
/// NO GLOBAL SINGLETON, BY OMISSION. The PHP kernel has to actively disable
/// <c>getInstance()</c> / <c>setInstance()</c> because its base container ships
/// them. This port simply never defines one, and must not grow one: reach the
/// container from <c>Kernel.Container()</c>, or receive it in
/// <c>IModule.Register(ModuleContainer)</c>. A static accessor would let any
/// window reach any service, which dissolves every scope rule in one line.
/// </para>
/// </remarks>
public sealed class CoreContainer : Container
{
    // Written once under SyncRoot and read from every thread thereafter, so the
    // field is volatile: without it a reader may observe a stale false long after
    // Freeze() returned, and the guard that exists to turn a late registration into
    // a development-time crash would let it through instead.
    private volatile bool _frozen;

    /// <summary>
    /// True once the kernel has materialized. Reads only, from then on.
    /// </summary>
    public bool IsFrozen => _frozen;

    /// <summary>
    /// Lock the container against further registration.
    /// </summary>
    /// <remarks>
    /// Called by the kernel at the END of materialization — after every module's
    /// <c>Boot()</c> has had its chance to register. Not after <c>Build()</c>,
    /// which is compile-only.
    /// </remarks>
    public void Freeze()
    {
        lock (SyncRoot)
        {
            _frozen = true;
        }
    }

    /// <summary>
    /// Release every port adapter and kernel service this container built. Called
    /// once, by <c>Kernel.ShutdownAsync</c>.
    /// </summary>
    /// <returns>The failures thrown out of disposal, or <c>null</c> on a clean teardown.</returns>
    /// <remarks>
    /// <para>
    /// WHY SHUTDOWN HAS TO DO THIS. The kernel used to flush the settings port and
    /// stop, leaving every other adapter to a finaliser — which for a managed-only
    /// type means never. A SQLite adapter never checkpoints its write-ahead log, so
    /// the last writes sit in a <c>-wal</c> file beside the database; a buffered
    /// logger loses the tail of its buffer, which is the part describing why the
    /// application is shutting down.
    /// </para>
    /// <para>
    /// Only what the container CONSTRUCTED is released — see <c>Container.Track</c>.
    /// An adapter the host built and handed over as an instance stays the host's to
    /// dispose, because the host may still be holding it.
    /// </para>
    /// </remarks>
    public ValueTask<List<Exception>?> DisposePortsAsync() => DisposeTrackedAsync();

    /// <inheritdoc />
    public override void Bind(Type abstractType, Func<IResolver, object> factory, bool shared = false)
    {
        AssertNotFrozen(nameof(Bind), abstractType);
        base.Bind(abstractType, factory, shared);
    }

    /// <inheritdoc />
    public override void Instance(Type abstractType, object instance)
    {
        AssertNotFrozen(nameof(Instance), abstractType);
        base.Instance(abstractType, instance);
    }

    private void AssertNotFrozen(string method, Type abstractType)
    {
        if (!IsFrozen)
        {
            return;
        }

        throw new InvalidOperationException(
            $"CoreContainer.{method}({Describe(abstractType)}) was called after the kernel froze the "
            + "container.\n"
            + "The application-lifetime container is sealed once every module has been wired, so that "
            + "nothing can register into it while actions are running. A binding added now would be "
            + "shared by every action for the rest of the process — which in a desktop application means "
            + "for the rest of the day.\n"
            + "Register per-action services in IModule.Register(ModuleContainer) instead, or bind the "
            + "port up front in Kernel.Configure().WithPorts(...).");
    }
}
