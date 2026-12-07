using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace AlfacodeTeam.ServicePlatform.Manifest;

/// <summary>The scope name used for actions the APPLICATION declares, rather than a module.</summary>
/// <remarks>
/// The counterpart of the PHP kernel's synthetic <c>__project__</c> scope. It has
/// no module and no <c>requires</c>, so its dependency graph is EMPTY: an
/// application-declared action loads zero modules unless it names some in its own
/// <c>requires[]</c>. That default is what keeps a thin host action cheap.
/// </remarks>
public static class KernelScopes
{
    /// <summary>The synthetic scope backing application-declared actions.</summary>
    public const string Application = "__application__";
}

/// <summary>One entry in the compiled service graph: a module domain and what it needs.</summary>
public sealed record ServiceEntry
{
    /// <summary>The <c>solves</c> domain this entry is keyed by.</summary>
    public required string Domain { get; init; }

    /// <summary>The module's short name, for messages.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The module's provider type, or <c>null</c> for the synthetic application
    /// scope — which contributes a scope and nothing to register.
    /// </summary>
    public Type? ModuleType { get; init; }

    /// <summary>Domains this one depends on. Already validated to exist.</summary>
    public IReadOnlyList<string> Requires { get; init; } = Array.Empty<string>();

    /// <summary>Contract names this module publishes. Informational.</summary>
    public IReadOnlyList<string> Exposes { get; init; } = Array.Empty<string>();
}

/// <summary>A filter alias and the arguments an action passed it.</summary>
/// <remarks>
/// Parsed at BOOT from <c>"throttle:60,1"</c>, not per dispatch. The string split
/// is the same every time an action runs, and an action a user clicks repeatedly
/// would otherwise pay for it repeatedly.
/// </remarks>
public sealed record FilterSpec(string Alias, IReadOnlyList<string> Arguments)
{
    /// <summary>Parse <c>"alias:arg1,arg2"</c>.</summary>
    public static FilterSpec Parse(string declaration)
    {
        var trimmed = (declaration ?? string.Empty).Trim();
        var colon = trimmed.IndexOf(':');

        if (colon < 0)
        {
            return new FilterSpec(trimmed, Array.Empty<string>());
        }

        var alias = trimmed[..colon].Trim();
        var arguments = trimmed[(colon + 1)..]
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        return new FilterSpec(alias, arguments);
    }

    /// <summary>An argument by position, or <paramref name="fallback"/>.</summary>
    public string Argument(int index, string fallback = "") =>
        index >= 0 && index < Arguments.Count ? Arguments[index] : fallback;

    /// <summary>An integer argument by position, or <paramref name="fallback"/>.</summary>
    public int IntArgument(int index, int fallback) =>
        index >= 0 && index < Arguments.Count && int.TryParse(Arguments[index], out var parsed)
            ? parsed
            : fallback;
}

/// <summary>How a handler method returns its result.</summary>
/// <remarks>
/// Determined once, at boot, so the execute stage does not re-inspect the return
/// type on every dispatch — and so a handler whose signature the kernel cannot
/// invoke is a startup failure rather than a cast exception the first time
/// somebody clicks the button.
/// </remarks>
public enum HandlerReturnKind
{
    /// <summary>Returns <c>ActionResult</c> directly.</summary>
    Synchronous = 0,

    /// <summary>Returns <c>Task&lt;ActionResult&gt;</c>.</summary>
    Task = 1,

    /// <summary>Returns <c>ValueTask&lt;ActionResult&gt;</c>.</summary>
    ValueTask = 2,
}

/// <summary>What the execute stage passes for one handler parameter.</summary>
/// <remarks>
/// <para>
/// HANDLER PARAMETERS BIND BY TYPE, and which type means what is decided ONCE, at
/// boot. The PHP kernel cannot do this: its handler receives
/// <c>($request, ...$routeParams)</c>, positionally, because an HTTP route's
/// parameters are strings pulled out of a path and there is no type to bind on.
/// A desktop action carries a real object, so the handler can simply declare what
/// it wants:
/// </para>
/// <code>
/// public Task&lt;ActionResult&gt; CreateAsync(CreateInvoiceInput input, CancellationToken ct)
/// </code>
/// <para>
/// Classifying at boot is what turns an unbindable signature into a STARTUP
/// failure naming the method and the parameter, instead of a reflection error the
/// first time a user clicks the button that calls it.
/// </para>
/// </remarks>
public enum HandlerParameterKind
{
    /// <summary>The whole <c>ActionRequest</c>, for a handler that needs the identity or an attribute.</summary>
    Request = 0,

    /// <summary>The action's <c>CancellationToken</c>.</summary>
    CancellationToken = 1,

    /// <summary>The caller's <c>Identity</c>, for a handler that only needs that.</summary>
    Identity = 2,

    /// <summary>The typed payload. At most one parameter may be this.</summary>
    Payload = 3,
}

/// <summary>One classified handler parameter.</summary>
public sealed record HandlerParameter(
    HandlerParameterKind Kind,
    Type ParameterType,
    string Name,
    bool IsOptional);

/// <summary>
/// One action, fully resolved: which type and method handle it, under which
/// scope, with which filters and dependencies.
/// </summary>
/// <remarks>
/// EVERYTHING EXPENSIVE OR FALLIBLE IS DONE HERE, AT BOOT. The controller type is
/// found, the method is located, its return shape is classified, the handler
/// string is split, and the filter arguments are parsed. What remains at dispatch
/// time is a dictionary lookup and a reflective call.
/// <para>
/// The PHP kernel makes its equivalent check (<c>ROUTE_VERIFY_HANDLERS</c>)
/// OPT-IN and off in production, because verifying a handler there means forcing
/// the autoloader to load every controller class. .NET has already loaded the
/// assembly to read its manifest, so the check is close to free — and it is
/// always on, which turns "that button does nothing on the installed build" into
/// a failure on the developer's machine.
/// </para>
/// </remarks>
public sealed record CompiledAction
{
    /// <summary>The action's full name, after group and module prefixes.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The module domain that owns this action. Handed to
    /// <c>ModuleContainer.MakeInScope</c>, which is how a controller reaches its
    /// own module's internals and no others.
    /// </summary>
    public required string Solves { get; init; }

    /// <summary>The controller type.</summary>
    public required Type ControllerType { get; init; }

    /// <summary>The handler method on that type.</summary>
    public required MethodInfo Method { get; init; }

    /// <summary>
    /// <see cref="Method"/> prepared for invocation, built once at boot.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="MethodInvoker"/> is BCL (no package, so the zero-dependency
    /// constraint holds) and does the argument marshalling and access checks ONCE at
    /// <c>Create</c>; <see cref="MethodBase.Invoke(object, object[])"/> redoes them
    /// on every call, and this call happens once per dispatch for the life of the
    /// process.
    /// </para>
    /// <para>
    /// It also does NOT wrap a handler's exception in a
    /// <see cref="TargetInvocationException"/>, which is worth more here than the
    /// saved allocation: the error stage classifies by exception TYPE, so unwrapping
    /// was load-bearing, and not having to unwrap means the handler's original stack
    /// arrives intact rather than re-thrown from a catch block.
    /// </para>
    /// <para>
    /// Built lazily rather than in the initialiser because <see cref="CompiledAction"/>
    /// is a record with <c>init</c> properties: the invoker must come from whatever
    /// <see cref="Method"/> finally holds, including after a <c>with</c> expression.
    /// </para>
    /// </remarks>
    public MethodInvoker Invoker => _invoker ??= MethodInvoker.Create(Method);

    private MethodInvoker? _invoker;

    /// <summary>How <see cref="Method"/> returns its result.</summary>
    public required HandlerReturnKind ReturnKind { get; init; }

    /// <summary>
    /// What to pass for each of <see cref="Method"/>'s parameters, classified at
    /// boot and in declaration order.
    /// </summary>
    public IReadOnlyList<HandlerParameter> Parameters { get; init; } = Array.Empty<HandlerParameter>();

    /// <summary>Filters this action opts into, in declaration order.</summary>
    public IReadOnlyList<FilterSpec> Filters { get; init; } = Array.Empty<FilterSpec>();

    /// <summary>Extra module domains this action needs, beyond its module's own.</summary>
    public IReadOnlyList<string> Requires { get; init; } = Array.Empty<string>();

    /// <summary>
    /// The memoisation key for this action's dependency graph. Constant per
    /// action, so it is computed at boot rather than rebuilt on each dispatch.
    /// </summary>
    public required string GraphKey { get; init; }

    /// <summary>A one-line description, for tooling.</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>True when this action was declared by the application rather than a module.</summary>
    public bool IsApplicationAction => Solves == KernelScopes.Application;
}

/// <summary>
/// Everything the boot pipeline compiled, held in memory for the life of the
/// process.
/// </summary>
/// <remarks>
/// <para>
/// IN MEMORY, NOT ON DISK — and this is the single largest intentional divergence
/// from the PHP kernel. There, every boot stage WRITES a manifest file
/// (<c>route-manifest.php</c>, <c>service-manifest.php</c>, …), because under
/// PHP-FPM each request re-executes the bootstrap and the compiled output has to
/// survive in a place the next process can read. That is also why the PHP kernel
/// needs <c>BOOT_CACHE</c>, a stamp file, and a documented warning that ~2ms and
/// ~150KB of writes per request is the cost of leaving it off.
/// </para>
/// <para>
/// A desktop application is ONE long-lived process. <c>Build()</c> runs once at
/// launch, so the compiled result can simply stay in memory: no cache files, no
/// stamp, no invalidation rules, no writable cache directory — which also means
/// nothing to get stale after a deploy, and nothing that needs write access to a
/// folder under Program Files.
/// </para>
/// <para>
/// The property the PHP cache exists to protect is kept: compilation happens
/// exactly once, and dispatch is a dictionary lookup.
/// </para>
/// </remarks>
public sealed class CompiledManifests
{
    public CompiledManifests(
        IReadOnlyDictionary<string, ServiceEntry> services,
        IReadOnlyDictionary<string, CompiledAction> actions,
        IReadOnlyDictionary<string, string> settings)
    {
        Services = services;
        Actions = actions;
        Settings = settings;
    }

    /// <summary>The service graph, keyed by module domain.</summary>
    public IReadOnlyDictionary<string, ServiceEntry> Services { get; }

    /// <summary>Every action, keyed by name.</summary>
    public IReadOnlyDictionary<string, CompiledAction> Actions { get; }

    /// <summary>The resolved settings, keyed by declared key.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; }

    /// <summary>An empty set, for a kernel that has not compiled yet and for tests.</summary>
    public static CompiledManifests Empty { get; } = new(
        new Dictionary<string, ServiceEntry>(0),
        new Dictionary<string, CompiledAction>(0),
        new Dictionary<string, string>(0));

    /// <summary>The domains solved by the given module types, for essential-module seeding.</summary>
    public IReadOnlyList<string> DomainsFor(IEnumerable<Type> moduleTypes)
    {
        ArgumentNullException.ThrowIfNull(moduleTypes);

        var wanted = new HashSet<Type>(moduleTypes);
        if (wanted.Count == 0)
        {
            return Array.Empty<string>();
        }

        return Services.Values
            .Where(entry => entry.ModuleType is not null && wanted.Contains(entry.ModuleType))
            .Select(static entry => entry.Domain)
            .ToArray();
    }

    /// <summary>Every action name, sorted. For a command palette, a menu, or diagnostics.</summary>
    public IReadOnlyList<string> ActionNames() => Actions.Keys.OrderBy(static n => n, StringComparer.Ordinal).ToArray();
}
