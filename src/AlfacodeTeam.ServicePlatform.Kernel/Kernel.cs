using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AlfacodeTeam.ServicePlatform.Boot;
using AlfacodeTeam.ServicePlatform.Config;
using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Contracts;
using AlfacodeTeam.ServicePlatform.Error;
using AlfacodeTeam.ServicePlatform.Error.Notifiers;
using AlfacodeTeam.ServicePlatform.Events;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Loading;
using AlfacodeTeam.ServicePlatform.Manifest;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;
using AlfacodeTeam.ServicePlatform.Ports;
using AlfacodeTeam.ServicePlatform.Security;
using AlfacodeTeam.ServicePlatform.Security.Contracts;
using AlfacodeTeam.ServicePlatform.Support;

namespace AlfacodeTeam.ServicePlatform;

/// <summary>
/// The application's entry point: declare what it is made of, build it, dispatch
/// actions.
/// </summary>
/// <remarks>
/// <para>
/// A typical desktop bootstrap, in full:
/// </para>
/// <code>
/// var kernel = Kernel.Configure()
///     .WithApplicationName("Ledger")
///     .WithSettingsFile()                       // environment, then .env.local, then .env
///     .WithPorts(ports => ports
///         .Bind&lt;IDatabasePort&gt;(_ => new SqliteAdapter(KernelPaths.DataFile("ledger.db")))
///         .Bind&lt;ILoggerPort&gt;(_ => new RollingFileLogger(KernelPaths.LogFile("app.log")))
///         .Bind&lt;IDialogPort&gt;(_ => new WpfDialogAdapter(Application.Current.Dispatcher)))
///     .WithSecurity(new LocalAccountLayer())
///     .WithModules(typeof(Invoices.Module), typeof(Customers.Module))
///     .WithEssentialModules(typeof(Auditing.Module))
///     .Build();
///
/// // From a window, a menu, a keyboard shortcut:
/// var result = await kernel.Actions.DispatchAsync("invoice.create", input, identity, ct);
/// if (result.IsFailure) ShowError(result.Error!);
/// </code>
/// <para>
/// TWO PHASES, AND THE SPLIT IS DELIBERATE. <see cref="Build"/> COMPILES: it
/// validates the configuration and builds the manifests, and constructs no
/// pipeline and wires no module. Materialization happens on first use of
/// <see cref="Actions"/> or <see cref="Container"/>: the pipeline is assembled,
/// every module's <c>Boot()</c> runs once, the pipeline is sealed and the
/// container is frozen.
/// </para>
/// <para>
/// The PHP kernel splits them so a process serving only one surface does not pay
/// to build the others. Here the reason is different and more useful: a desktop
/// application wants to validate its configuration BEFORE it shows a window, so
/// that a bad install produces one clear message at startup rather than a splash
/// screen followed by a failure. <see cref="Build"/> is that check, and it is safe
/// to call before any UI exists.
/// </para>
/// <para>
/// THE BUILDER IS NOT THREAD-SAFE AND DOES NOT NEED TO BE. It is used once, on the
/// startup path, before anything else exists. What IS thread-safe is everything it
/// produces: the frozen container, the sealed pipeline, the compiled manifests.
/// </para>
/// </remarks>
public sealed class Kernel
{
    private readonly List<ISecurityLayer> _securityLayers = new();
    private readonly List<Type> _moduleTypes = new();
    private readonly List<Type> _essentialModules = new();
    private readonly List<ApplicationAction> _applicationActions = new();
    private readonly List<string> _disabledActions = new();
    private readonly List<Action<PortBinder>> _portConfigurations = new();

    private CoreContainer _core = new();
    private ISettingsSource _settings = new EnvironmentSettingsSource();
    private ErrorPipeline? _errors;
    private IBootStage[]? _stages;

    private CompiledManifests _manifests = CompiledManifests.Empty;
    private ConfigRepository _config = ConfigRepository.Empty;
    private ActionPipeline? _actions;
    private EventBus? _events;

    private bool _built;
    private bool _materialized;

    private Kernel()
    {
    }

    /// <summary>Start configuring a kernel.</summary>
    public static Kernel Configure() => new();

    // ── Configuration ────────────────────────────────────────────────────────

    /// <summary>
    /// The folder name used under the user's profile for data, logs and cache.
    /// </summary>
    /// <remarks>
    /// Set it before anything reads a path. Changing it later strands whatever was
    /// already written under the old name.
    /// </remarks>
    public Kernel WithApplicationName(string name)
    {
        AssertNotBuilt(nameof(WithApplicationName));
        KernelPaths.ApplicationName = name;
        return this;
    }

    /// <summary>
    /// Bind the port adapters. MERGES with any previous call.
    /// </summary>
    /// <remarks>
    /// Merging rather than replacing is what lets a shared base bootstrap bind the
    /// common ports and a specific entry point add or override its own — the same
    /// inheritance-safe behaviour the PHP builder has, for the same reason.
    /// </remarks>
    public Kernel WithPorts(Action<PortBinder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        AssertNotBuilt(nameof(WithPorts));

        _portConfigurations.Add(configure);
        return this;
    }

    /// <summary>
    /// Where declared settings are read from. Replaces the default (the process
    /// environment).
    /// </summary>
    public Kernel WithSettings(ISettingsSource settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AssertNotBuilt(nameof(WithSettings));

        _settings = settings;
        return this;
    }

    /// <summary>
    /// Read settings from the environment first, then <c>.env.local</c>, then
    /// <c>.env</c>.
    /// </summary>
    /// <param name="directory">
    /// Where to look for the files. Defaults to the install directory, which is
    /// where a developer's checkout puts them.
    /// </param>
    /// <remarks>
    /// ENVIRONMENT FIRST, DELIBERATELY. <c>MY_SETTING=x app.exe</c> then does what
    /// it looks like it does. The PHP deployments learned this in the other order:
    /// a committed <c>.env</c> silently outranked the shell, so prefixing a command
    /// appeared to do nothing and the only workaround was remembering to edit a
    /// second file.
    /// </remarks>
    public Kernel WithSettingsFile(string? directory = null)
    {
        AssertNotBuilt(nameof(WithSettingsFile));

        var root = directory ?? KernelPaths.InstallDirectory;

        return WithSettings(new ChainedSettingsSource(
            new EnvironmentSettingsSource(),
            new DotEnvSettingsSource(Path.Combine(root, ".env.local")),
            new DotEnvSettingsSource(Path.Combine(root, ".env"))));
    }

    /// <summary>
    /// Install security layers, in order, cheapest first. APPENDS to any previous
    /// call.
    /// </summary>
    /// <remarks>
    /// The kernel ships NO layers. A single-user tool needs none; an application
    /// with accounts provides its own, or installs one from a module. There is no
    /// default, because a default would either be a security control nobody chose
    /// or a permissive one nobody noticed.
    /// </remarks>
    public Kernel WithSecurity(params ISecurityLayer[] layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        AssertNotBuilt(nameof(WithSecurity));

        _securityLayers.AddRange(layers.Where(static layer => layer is not null));
        return this;
    }

    /// <summary>
    /// Register modules. APPENDS and de-duplicates, preserving the order given.
    /// </summary>
    public Kernel WithModules(params Type[] moduleTypes)
    {
        ArgumentNullException.ThrowIfNull(moduleTypes);
        AssertNotBuilt(nameof(WithModules));

        foreach (var moduleType in moduleTypes)
        {
            if (moduleType is null)
            {
                continue;
            }

            if (!typeof(IModule).IsAssignableFrom(moduleType))
            {
                throw new ArgumentException(
                    $"{moduleType.FullName} is registered as a module but does not implement "
                    + $"{nameof(IModule)}.",
                    nameof(moduleTypes));
            }

            if (moduleType.IsAbstract || moduleType.IsInterface)
            {
                throw new ArgumentException(
                    $"{moduleType.FullName} is abstract and cannot be a module provider.",
                    nameof(moduleTypes));
            }

            if (!_moduleTypes.Contains(moduleType))
            {
                _moduleTypes.Add(moduleType);
            }
        }

        return this;
    }

    /// <summary>Register a module.</summary>
    public Kernel WithModule<TModule>() where TModule : IModule => WithModules(typeof(TModule));

    /// <summary>
    /// Modules loaded into EVERY action's container, whatever its dependency graph
    /// says.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Use sparingly: each one is pure per-action cost, paid by every action
    /// forever. It is for per-action infrastructure that cannot be an
    /// application-lifetime port because it holds per-action state — an audit
    /// trail that records who did what, a per-user tenant connection.
    /// </para>
    /// <para>
    /// The rule of thumb, unchanged from the PHP kernel: stateless and always
    /// needed → a PORT; stateful and always needed → ESSENTIAL; needed by some
    /// actions → an ordinary module with <c>requires[]</c>.
    /// </para>
    /// <para>
    /// An essential module must ALSO be in <see cref="WithModules"/>; the boot
    /// fails otherwise, because a silently-absent essential means every action
    /// quietly lacks what it was meant to provide.
    /// </para>
    /// </remarks>
    public Kernel WithEssentialModules(params Type[] moduleTypes)
    {
        ArgumentNullException.ThrowIfNull(moduleTypes);
        AssertNotBuilt(nameof(WithEssentialModules));

        foreach (var moduleType in moduleTypes.Where(static t => t is not null))
        {
            if (!_essentialModules.Contains(moduleType))
            {
                _essentialModules.Add(moduleType);
            }
        }

        return this;
    }

    /// <summary>
    /// Actions the application declares itself. Compiled LAST, so they override a
    /// module's action of the same name.
    /// </summary>
    public Kernel WithActions(params ApplicationAction[] actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        AssertNotBuilt(nameof(WithActions));

        _applicationActions.AddRange(actions.Where(static a => a is not null));
        return this;
    }

    /// <summary>
    /// Action names, or whole module domains, this application refuses to expose.
    /// </summary>
    /// <remarks>
    /// The third verb beside override and conflict: a module OWNS its actions, and
    /// the application deploying it decides which exist — without forking it. An
    /// entry matching nothing FAILS the boot, because a misspelled entry would
    /// look like the action was disabled while leaving it exposed.
    /// </remarks>
    public Kernel WithDisabledActions(params string[] specs)
    {
        ArgumentNullException.ThrowIfNull(specs);
        AssertNotBuilt(nameof(WithDisabledActions));

        _disabledActions.AddRange(specs.Where(static s => !string.IsNullOrWhiteSpace(s)));
        return this;
    }

    /// <summary>
    /// Where failures are reported. Defaults to a local file under the user's app
    /// data.
    /// </summary>
    public Kernel WithErrorPipeline(ErrorPipeline pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        AssertNotBuilt(nameof(WithErrorPipeline));

        _errors = pipeline;
        return this;
    }

    /// <summary>
    /// Replace the boot stages. For tests, and for a host that needs an extra
    /// startup check of its own.
    /// </summary>
    /// <remarks>
    /// Add to <see cref="BootPipeline.DefaultStages"/> rather than replacing it,
    /// unless the intent really is to skip a kernel invariant — each default stage
    /// exists because its absence produced a defect somewhere a long way from the
    /// cause.
    /// </remarks>
    public Kernel WithBootStages(params IBootStage[] stages)
    {
        ArgumentNullException.ThrowIfNull(stages);
        AssertNotBuilt(nameof(WithBootStages));

        _stages = stages;
        return this;
    }

    // ── Build ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Validate the configuration and compile the manifests.
    /// </summary>
    /// <remarks>
    /// Compile-only: no pipeline is constructed and no module is wired. Call it
    /// before showing a window, so a bad install fails with one clear message
    /// instead of a splash screen and then nothing.
    /// </remarks>
    /// <exception cref="BootFailureException">The configuration is not sound.</exception>
    public Kernel Build()
    {
        if (_built)
        {
            return this;
        }

        var binder = new PortBinder(_core);
        foreach (var configure in _portConfigurations)
        {
            configure(binder);
        }

        var reader = new ManifestReader();
        var context = new BootContext(
            _moduleTypes,
            _core,
            reader,
            _settings,
            _securityLayers,
            _applicationActions,
            _disabledActions,
            _essentialModules);

        var pipeline = new BootPipeline(_stages);
        _manifests = pipeline.Run(context);
        _config = new ConfigRepository(_manifests.Settings);

        _built = true;
        return this;
    }

    /// <summary>
    /// Construct the pipeline, wire every module once, seal and freeze.
    /// </summary>
    private void Materialize()
    {
        if (_materialized)
        {
            return;
        }

        EnsureBuilt();

        var errors = _errors ?? BuildDefaultErrorPipeline();

        // The logger is passed EXPLICITLY and may be null. It is not defaulted to
        // a no-op logger: an event-listener exception that is both swallowed and
        // silently unlogged is indistinguishable from an event that was never
        // dispatched, and a null-object default is how a codebase arrives at that
        // state without anyone choosing it.
        var logger = _core.Has<ILoggerPort>() ? _core.Make<ILoggerPort>() : null;

        // Locals throughout, assigned to the nullable fields only at the end.
        // Not a style preference: reading a `?` field back immediately after
        // writing it is how a method ends up full of null-forgiving `!`
        // operators, and each one of those is a place the compiler has stopped
        // checking.
        var events = new EventBus(_core, logger);

        // Built once here and shared with the loader, so a module author who puts
        // a field on their provider does not get two objects.
        var providers = BuildProviders();

        var loader = new OnDemandLoader(_core, _essentialModules, providers);

        var actions = new ActionPipeline(
            new SecurityGateway(_securityLayers),
            _core,
            errors,
            _manifests,
            loader,
            _manifests.DomainsFor(_essentialModules));

        // Bound BEFORE module boot, so a module can read configuration and resolve
        // kernel services while deciding what to wire.
        _core.Instance(_config);
        _core.Instance(_manifests);
        _core.Instance(events);
        _core.Instance(errors);
        _core.Instance(actions);

        foreach (var moduleType in _moduleTypes)
        {
            var provider = providers[moduleType];

            // A boot context PER MODULE, carrying a bus view that attributes this
            // module's subscriptions to its own scope. That attribution is what
            // lets a listener resolve its own module's internal bindings; a single
            // shared context would subscribe everything at kernel scope, where a
            // listener needing its own repository is refused by the scope rule
            // that exists to protect that module from everybody else.
            var bootContext = new KernelBootContext(
                actions,
                events.ForModule(provider.Solves),
                _config,
                _core);

            try
            {
                provider.Boot(bootContext);
            }
            catch (Exception e) when (e is not BootFailureException)
            {
                throw new BootFailureException(
                    $"{moduleType.FullName}.Boot() failed: {e.Message}\n"
                    + "Boot() runs once at startup and registers hooks, filter aliases and event "
                    + "subscriptions. It must not do I/O or resolve per-action services — those do not "
                    + "exist yet.",
                    stage: "module-boot",
                    innerException: e);
            }
        }

        // Sealed BEFORE the container is frozen: sealing assembles the stage list,
        // which resolves each hook stage from the container.
        actions.Seal();
        _core.Freeze();

        // Published only once everything above has succeeded. If a module's
        // Boot() threw, or a declared filter alias turned out to be unregistered,
        // the kernel stays UNMATERIALIZED — so a caller that catches the failure
        // and then touches Actions again gets the same startup error rather than a
        // half-wired pipeline that happens to answer.
        _events = events;
        _actions = actions;
        _materialized = true;
    }

    private Dictionary<Type, IModule> BuildProviders()
    {
        var providers = new Dictionary<Type, IModule>(_moduleTypes.Count);

        foreach (var moduleType in _moduleTypes)
        {
            try
            {
                providers[moduleType] = (IModule)Activator.CreateInstance(moduleType)!;
            }
            catch (Exception e)
            {
                throw new BootFailureException(
                    $"Could not construct the module provider {moduleType.FullName}: {e.Message}\n"
                    + "A module provider needs a public parameterless constructor and must do no work "
                    + "in it.",
                    stage: "module-boot",
                    innerException: e);
            }
        }

        return providers;
    }

    /// <summary>
    /// The default error pipeline: the application's logger when one is bound,
    /// plus the guaranteed local file.
    /// </summary>
    private ErrorPipeline BuildDefaultErrorPipeline()
    {
        if (!_core.Has<ILoggerPort>())
        {
            return ErrorPipeline.Default();
        }

        return ErrorPipeline
            .WithNotifiers(new LoggerNotifier(_core.Make<ILoggerPort>()))
            .Fallback(new FileNotifier());
    }

    // ── Entry points ─────────────────────────────────────────────────────────

    /// <summary>
    /// The action pipeline. Materializes the kernel on first access.
    /// </summary>
    public ActionPipeline Actions
    {
        get
        {
            Materialize();
            return _actions!;
        }
    }

    /// <summary>
    /// The application-lifetime container, frozen. Materializes on first access.
    /// </summary>
    /// <remarks>
    /// For a host that must resolve a port directly — a window needing the dialog
    /// adapter, a background timer needing the queue. Business logic reaches
    /// services through an action, not through here.
    /// </remarks>
    public CoreContainer Container
    {
        get
        {
            Materialize();
            return _core;
        }
    }

    /// <summary>
    /// The event bus. Materializes on first access.
    /// </summary>
    public EventBus Events
    {
        get
        {
            Materialize();
            return _events!;
        }
    }

    /// <summary>
    /// The compiled configuration. Available after <see cref="Build"/>, and does
    /// NOT materialize — so startup code and tooling can read settings without
    /// standing up the pipeline.
    /// </summary>
    public ConfigRepository Config
    {
        get
        {
            EnsureBuilt();
            return _config;
        }
    }

    /// <summary>
    /// What the boot compiled: every action, the service graph, the resolved
    /// settings. Does not materialize.
    /// </summary>
    /// <remarks>
    /// Useful in its own right on the desktop: a command palette, a keyboard-
    /// shortcut editor or a diagnostics screen can enumerate everything the
    /// application can do without any of it having run.
    /// </remarks>
    public CompiledManifests Manifests
    {
        get
        {
            EnsureBuilt();
            return _manifests;
        }
    }

    /// <summary>Has <see cref="Build"/> run?</summary>
    public bool IsBuilt => _built;

    /// <summary>Have the pipeline and modules been wired?</summary>
    public bool IsMaterialized => _materialized;

    /// <summary>
    /// Flush what buffers and release what holds a handle, on the way out.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it when the application is closing. It does two things, in this order,
    /// and the order is the point: FLUSH, then DISPOSE. The settings port buffers
    /// writes so a window saving its layout on every resize does not hit the disk
    /// sixty times a second, which means the last few writes are in memory — and
    /// disposing the adapter that owns that buffer before asking it to flush loses
    /// exactly the writes this method exists to save.
    /// </para>
    /// <para>
    /// Then every port adapter the container built is disposed. Leaving that to the
    /// finaliser means never for a managed-only type: a SQLite adapter never
    /// checkpoints its write-ahead log, and a buffered logger loses the tail of its
    /// buffer, which is the part describing why the application is shutting down.
    /// </para>
    /// <para>
    /// IT IS BEST EFFORT THROUGHOUT, deliberately. An exception here would turn
    /// "the application could not save your column widths" into "the application
    /// crashed on exit", which is what the user remembers. Nothing is thrown; a host
    /// that wants to know reads the returned count.
    /// </para>
    /// <para>
    /// IDEMPOTENT: a second call releases nothing and returns 0, so a host with both
    /// a window-closing handler and a process-exit handler can call it from both.
    /// </para>
    /// </remarks>
    /// <returns>How many teardown steps failed. 0 on a clean shutdown.</returns>
    public async System.Threading.Tasks.Task<int> ShutdownAsync(
        System.Threading.CancellationToken cancellationToken = default)
    {
        if (!_materialized)
        {
            return 0;
        }

        var failed = 0;

        // FLUSH FIRST — see the remarks. The buffer belongs to the adapter that is
        // about to be disposed.
        if (_core.Has<ISettingsPort>())
        {
            try
            {
                await _core.Make<ISettingsPort>().FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                failed++;
            }
        }

        try
        {
            var failures = await _core.DisposePortsAsync().ConfigureAwait(false);
            failed += failures?.Count ?? 0;
        }
        catch (Exception)
        {
            failed++;
        }

        return failed;
    }

    private void EnsureBuilt()
    {
        if (_built)
        {
            return;
        }

        throw new InvalidOperationException(
            "The kernel has not been built. Call Build() at the end of the configuration chain:\n"
            + "  var kernel = Kernel.Configure().WithModules(...).Build();");
    }

    private void AssertNotBuilt(string method)
    {
        if (!_built)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Kernel.{method}() was called after Build().\n"
            + "The configuration is compiled and validated by Build(), so changing it afterwards would "
            + "mean the application running on something the boot never checked. Configure the kernel "
            + "fully, then build it once.");
    }

    /// <summary>What the kernel hands a module during <c>Boot()</c>.</summary>
    private sealed class KernelBootContext : IKernelBootContext
    {
        public KernelBootContext(
            ActionPipeline actions,
            EventBus events,
            ConfigRepository config,
            IResolver ports)
        {
            Actions = actions;
            Events = events;
            Config = config;
            Ports = ports;
        }

        public ActionPipeline Actions { get; }

        public EventBus Events { get; }

        public ConfigRepository Config { get; }

        public IResolver Ports { get; }
    }
}
