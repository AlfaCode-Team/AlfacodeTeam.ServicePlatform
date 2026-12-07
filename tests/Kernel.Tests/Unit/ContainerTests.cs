using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Ports;
using KernelTests.Fixtures;
using KernelTests.Harness;

namespace KernelTests.Unit;

/// <summary>Scope isolation, autowiring and lifetimes of the two containers.</summary>
public static class ContainerTests
{
    private const string Area = "Container: scope isolation and autowiring";

    public static void Register(TestRegistry r)
    {
        r.Add(Area, "Reset on a container that resolved nothing does not throw", () =>
        {
            // A REGRESSION TEST FOR A NullReferenceException OUT OF PUBLIC API. The
            // creation-gate table is allocated on first use by the shared-binding
            // path, so a container that has resolved nothing — or only transients —
            // never has one; ClearAll() dereferenced it unconditionally. Reset() is
            // documented as the entry point for a host that POOLS containers, which
            // means the very first call on a pooled container threw.
            //
            // The compiler had been reporting it as CS8602 all along.
            var core = new CoreContainer();
            var container = new ModuleContainer(core);

            container.Reset();

            // And again after it HAS built something shared, so the fix did not simply
            // stop clearing a table that was there.
            container.Bind<IRepo>(_ => new Repo(), shared: true);
            _ = container.Make<IRepo>();

            container.Reset();
            Assert.False(container.Has<IRepo>(), "Reset left the binding in place");
        });

        r.Add(Area, "BindInternal resolves from its owning scope", () =>
        {
            var container = new ModuleContainer(new CoreContainer());
            container.SetScope("billing");
            container.BindInternal<IRepo>(_ => new Repo());

            Assert.NotNull(container.MakeInScope<IRepo>("billing"));
        });

        r.Add(Area, "BindInternal throws ScopeViolationException from another module's scope", () =>
        {
            var container = new ModuleContainer(new CoreContainer());
            container.SetScope("billing");
            container.BindInternal<IRepo>(_ => new Repo());

            var error = Assert.Throws<ScopeViolationException>(() => container.MakeInScope<IRepo>("shipping"));
            Assert.Contains(error.Message, "billing");
        });

        r.Add(Area, "BindInternal throws ScopeViolationException from kernel scope", () =>
        {
            var container = new ModuleContainer(new CoreContainer());
            container.SetScope("billing");
            container.BindInternal<IRepo>(_ => new Repo());

            Assert.Throws<ScopeViolationException>(() => container.Make<IRepo>());
        });

        r.Add(Area, "a public Bind resolves from every scope", () =>
        {
            var container = new ModuleContainer(new CoreContainer());
            container.SetScope("billing");
            container.Bind<IService>(_ => new ServiceImpl(new Repo()));

            Assert.NotNull(container.Make<IService>());
            Assert.NotNull(container.MakeInScope<IService>("shipping"));
        });

        r.Add(Area, "a public binding's factory can reach its own module's internal binding", () =>
        {
            // The subtle one: the owning scope is pushed while the factory runs, so the
            // internal dependency resolves. Resolved from kernel scope, where the outer
            // binding is public and the inner one is not.
            var container = new ModuleContainer(new CoreContainer());
            container.SetScope("billing");
            container.BindInternal<IRepo>(_ => new Repo());
            container.Bind<IService>(resolver => new ServiceImpl(resolver.Make<IRepo>()));

            Assert.NotNull(container.Make<IService>());
        });

        r.Add(Area, "MakeInScope lets a controller reach its own module's internals and no other module's", () =>
        {
            var container = new ModuleContainer(new CoreContainer());
            container.SetScope("billing");
            container.BindInternal<IRepo>(_ => new Repo());

            Assert.NotNull(container.MakeInScope<ScopedController>("billing").Store);
            Assert.Throws<ScopeViolationException>(() => container.MakeInScope<ScopedController>("shipping"));
        });

        r.Add(Area, "a real module's Register keeps its repository internal and its service public", () =>
        {
            var container = new ModuleContainer(new CoreContainer());
            container.SetScope("greeting.core");
            new GreetingModule().Register(container);

            Assert.NotNull(container.Make<IGreetingService>());
            Assert.Throws<ScopeViolationException>(() => container.Make<IGreetingRepository>());
        });

        r.Add(Area, "constructor autowiring builds a concrete type from its bound dependencies", () =>
        {
            var core = new CoreContainer();
            core.Bind<IRepo>(_ => new Repo());

            var built = core.Make<ServiceImpl>();
            Assert.True(built.Store is Repo, "the bound IRepo should have been injected");
        });

        r.Add(Area, "a constructor cycle throws CircularDependencyException", () =>
        {
            var error = Assert.Throws<CircularDependencyException>(() => new CoreContainer().Make<CycleA>());
            Assert.Contains(error.Message, "CycleA");
        });

        r.Add(Area, "an optional parameter with an unbound interface type receives its default", () =>
        {
            var holder = new CoreContainer().Make<OptionalHolder>();
            Assert.Null(holder.Port);
        });

        r.Add(Area, "an optional parameter whose type resolves but fails deeper is NOT silently defaulted", () =>
        {
            // DependsOnMissing resolves fine as a type, but its own parameter IMissingPort is
            // unbound. Defaulting OptionalHolderOverDep.dep to null would hide that wiring gap.
            var error = Assert.Throws<EntryNotFoundException>(() => new CoreContainer().Make<OptionalHolderOverDep>());
            Assert.Equal<Type?>(typeof(IMissingPort), error.MissingType);
        });

        r.Add(Area, "CoreContainer.Freeze makes Bind and Instance throw", () =>
        {
            var core = new CoreContainer();
            core.Freeze();

            Assert.Throws<InvalidOperationException>(() => core.Bind<IRepo>(_ => new Repo()));
            Assert.Throws<InvalidOperationException>(() => core.Instance<IRepo>(new Repo()));
        });

        r.Add(Area, "a shared binding returns one instance; a transient binding returns a new one", () =>
        {
            var core = new CoreContainer();
            core.Bind<IRepo>(_ => new Repo(), shared: true);
            core.Bind<IService>(_ => new ServiceImpl(new Repo()));

            Assert.True(object.ReferenceEquals(core.Make<IRepo>(), core.Make<IRepo>()), "shared should reuse");
            Assert.False(object.ReferenceEquals(core.Make<IService>(), core.Make<IService>()), "transient should not");
        });

        r.Add(Area, "a module container delegates unbound types to the core container", () =>
        {
            var core = new CoreContainer();
            var clock = new FrozenClock();
            core.Instance<IClockPort>(clock);

            var module = new ModuleContainer(core);
            Assert.True(object.ReferenceEquals(clock, module.Make<IClockPort>()));
        });

        r.Add(Area, "IResolver.Build autowires a concrete type, ignoring its own binding", () =>
        {
            var core = new CoreContainer();
            core.Bind<ServiceImpl>(_ => throw new InvalidOperationException("this binding must be ignored"));
            core.Bind<IRepo>(_ => new Repo());

            var built = Assert.NotNull(core.Build(typeof(ServiceImpl)) as ServiceImpl);
            Assert.True(built.Store is Repo);
        });

        r.Add(Area, "Bind<TAbstract, TConcrete>() to a different concrete type resolves", () =>
        {
            var core = new CoreContainer();
            core.Bind<IRepo, Repo>();

            Assert.NotNull(core.Make<IRepo>());
        });

        // REGRESSION TEST for a fatal bug this suite found before anything ran.
        //
        // BindInternal<TConcrete>() binds a factory that CONSTRUCTS the same type it
        // is bound for. The resolution context used one undifferentiated stack, so
        // the factory pushed Repo, the constructor pushed Repo again, the duplicate
        // looked like a cycle, and every BindInternal<TConcrete>() in the framework
        // threw CircularDependencyException — pointing the reader at a cycle in
        // their own constructors that did not exist.
        //
        // The fix tracks the PHASE of each entry: "resolving the binding for T" and
        // "constructing T" legitimately nest, while a real cycle repeats within one
        // phase. If this test ever fails again, that distinction has been lost.
        r.Add(Area, "BindInternal<TConcrete>() resolves its own concrete type (autowired, not recursive)", () =>
        {
            var container = new ModuleContainer(new CoreContainer());
            container.SetScope("billing");
            container.BindInternal<Repo>();

            Assert.NotNull(container.MakeInScope<Repo>("billing"));
        });

        // DISPOSAL. The kernel used to dispose nothing at all: a per-action
        // container was built, resolved from, and dropped, so a disposable a module
        // bound per action waited on a finaliser — which for a managed-only type is
        // never. On the desktop that is a slow leak; under the server surface it is a
        // socket or a file handle per request in a process meant to run for weeks.
        r.AddAsync(Area, "DisposeScopeAsync releases what the container built, in reverse construction order", async () =>
        {
            var closed = new List<string>();
            var container = new ModuleContainer(new CoreContainer());
            container.SetScope("billing");

            // Inner is built FIRST, as Outer's dependency, so it must be released LAST.
            container.BindInternal<Closeable>(_ => new Closeable("inner", closed));
            container.Bind<Holder>(r2 => new Holder(r2.Make<Closeable>(), closed), shared: true);

            container.MakeInScope<Holder>("billing");
            Assert.Equal(0, closed.Count);

            var failures = await container.DisposeScopeAsync();

            Assert.Null(failures);
            Assert.SequenceEqual(new[] { "outer", "inner" }, closed,
                "a dependent must be released before the dependency it still holds");
        });

        r.AddAsync(Area, "DisposeScopeAsync is idempotent and does not release a stored instance", async () =>
        {
            var closed = new List<string>();
            var container = new ModuleContainer(new CoreContainer());
            container.SetScope("billing");

            // Instance() hands over an object the CALLER built and may still hold.
            // Disposing it here would tear down something the container does not own.
            var theirs = new Closeable("theirs", closed);
            container.Instance(theirs);
            container.BindInternal<Closeable2>(_ => new Closeable2("ours", closed));
            container.MakeInScope<Closeable2>("billing");

            await container.DisposeScopeAsync();
            Assert.SequenceEqual(new[] { "ours" }, closed, "only what the container built is its to release");

            await container.DisposeScopeAsync();
            Assert.SequenceEqual(new[] { "ours" }, closed, "a second call must release nothing again");
        });

        r.AddAsync(Area, "a type-to-type binding is disposed ONCE, not twice", async () =>
        {
            // Bind(abstract, concrete) is a factory that calls IResolver.Build, so
            // one object reaches the disposal tracker down two paths. Disposing it
            // twice is an ObjectDisposedException at best and a double release of a
            // native handle at worst.
            // Autowired, so the type takes no constructor arguments and counts its
            // own disposals on a static instead.
            CountsItsOwnDisposals.Count = 0;

            var container = new ModuleContainer(new CoreContainer());
            container.SetScope("billing");
            container.Bind(typeof(ICloseable), typeof(CountsItsOwnDisposals), shared: true);

            container.MakeInScope<ICloseable>("billing");
            await container.DisposeScopeAsync();

            Assert.Equal(1, CountsItsOwnDisposals.Count);
        });

        r.AddAsync(Area, "one failing Dispose does not strand the rest, and is reported", async () =>
        {
            var closed = new List<string>();
            var container = new ModuleContainer(new CoreContainer());
            container.SetScope("billing");
            container.BindInternal<Closeable>(_ => new Closeable("good", closed));
            container.Bind<Holder>(r2 => new Holder(r2.Make<Closeable>(), closed, throwOnDispose: true), shared: true);

            container.MakeInScope<Holder>("billing");

            var failures = await container.DisposeScopeAsync();

            Assert.NotNull(failures);
            Assert.Equal(1, failures!.Count);

            // "outer" is logged by Holder.DisposeAsync BEFORE it throws, and "good"
            // is the assertion that matters: the sweep carried on past the throw and
            // released the dependency behind it.
            Assert.SequenceEqual(new[] { "outer", "good" }, closed,
                "the handles behind a throwing Dispose must still be released");
        });
    }
}

public interface ICloseable
{
}

/// <summary>Records its own disposal, so ordering is observable.</summary>
public sealed class Closeable(string name, List<string> log) : ICloseable, IDisposable
{
    public void Dispose() => log.Add(name);
}

/// <summary>Autowirable (no constructor arguments), so it can be bound type-to-type.</summary>
public sealed class CountsItsOwnDisposals : ICloseable, IDisposable
{
    public static int Count;

    public void Dispose() => Count++;
}

/// <summary>A second disposable type, so two can be bound in one container.</summary>
public sealed class Closeable2(string name, List<string> log) : IAsyncDisposable
{
    public ValueTask DisposeAsync()
    {
        log.Add(name);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Holds a disposable, so construction order and release order can differ.</summary>
public sealed class Holder(Closeable inner, List<string> log, bool throwOnDispose = false) : IAsyncDisposable
{
    public Closeable Inner { get; } = inner;

    public ValueTask DisposeAsync()
    {
        log.Add("outer");

        if (throwOnDispose)
        {
            throw new InvalidOperationException("the socket was already gone");
        }

        return ValueTask.CompletedTask;
    }
}

public interface IRepo
{
}

public sealed class Repo : IRepo
{
}

public interface IService
{
}

public sealed class ServiceImpl : IService
{
    public ServiceImpl(IRepo store)
    {
        Store = store;
    }

    public IRepo Store { get; }
}

public sealed class ScopedController
{
    public ScopedController(IRepo store)
    {
        Store = store;
    }

    public IRepo Store { get; }
}

public sealed class CycleA
{
    public CycleA(CycleB other)
    {
    }
}

public sealed class CycleB
{
    public CycleB(CycleA other)
    {
    }
}

public interface IMissingPort
{
}

public sealed class OptionalHolder
{
    public OptionalHolder(IMissingPort? port = null)
    {
        Port = port;
    }

    public IMissingPort? Port { get; }
}

public sealed class DependsOnMissing
{
    public DependsOnMissing(IMissingPort port)
    {
    }
}

public sealed class OptionalHolderOverDep
{
    public OptionalHolderOverDep(DependsOnMissing? dep = null)
    {
    }
}
