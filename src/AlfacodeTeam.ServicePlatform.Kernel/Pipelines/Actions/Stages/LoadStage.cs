using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Loading;
using AlfacodeTeam.ServicePlatform.Manifest;

namespace AlfacodeTeam.ServicePlatform.Pipelines.Actions.Stages;

/// <summary>
/// Calculates the action's dependency graph and builds its container.
/// </summary>
/// <remarks>
/// <para>
/// This is where "load only what is needed" costs something, and where the
/// memoisation below earns its keep. The graph for a given action cannot change
/// while the process runs — the manifests were compiled once at launch — so it is
/// calculated the first time that action is dispatched and reused forever after.
/// A grid whose rows each dispatch an action pays the traversal once, not once per
/// row.
/// </para>
/// <para>
/// THE CACHE IS WRITE-ONCE AND IDEMPOTENT, so a race between two threads
/// recomputes the same immutable value and last-write-wins is harmless.
/// </para>
/// <para>
/// ESSENTIAL DOMAINS ARE RESOLVED THROUGH THE GRAPH, not merely appended. The PHP
/// kernel records what appending cost: an essential module seeded by name alone
/// arrived without its own transitive dependencies, and failed with an unbound
/// contract on every action that had not happened to pull them in.
/// </para>
/// </remarks>
public sealed class LoadStage : IActionStage
{
    private readonly DependencyGraphCalculator _calculator;
    private readonly OnDemandLoader _loader;
    private readonly IReadOnlyList<string> _essentialDomains;
    private readonly ConcurrentDictionary<string, DependencyGraph> _graphs = new(StringComparer.Ordinal);

    public LoadStage(
        DependencyGraphCalculator calculator,
        OnDemandLoader loader,
        IReadOnlyList<string>? essentialDomains = null)
    {
        ArgumentNullException.ThrowIfNull(calculator);
        ArgumentNullException.ThrowIfNull(loader);

        _calculator = calculator;
        _loader = loader;
        _essentialDomains = essentialDomains ?? Array.Empty<string>();
    }

    /// <inheritdoc />
    public async ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(next);

        var descriptor = request.RequireDescriptor();

        // The static lambda plus the state argument matters on a hot path: a
        // capturing lambda allocates a closure on EVERY call, including the ones
        // that hit the cache and never invoke it.
        var graph = _graphs.GetOrAdd(
            descriptor.GraphKey,
            static (_, state) => state.Stage.Calculate(state.Descriptor),
            (Stage: this, Descriptor: descriptor));

        var container = _loader.Load(graph, request.Identity);

        // THIS STAGE OWNS THE CONTAINER'S LIFETIME, because it is the stage that
        // created it. Nothing used to release one: a container was built per action
        // and dropped, so anything disposable a module bound per action waited for a
        // finaliser. A desktop app leaked slowly; a server surface leaks a handle per
        // request in a process meant to run for weeks.
        ActionResult result;

        try
        {
            result = await next(request.WithContainer(container)).ConfigureAwait(false);
        }
        catch
        {
            // The action is already failing, and THAT is the fault worth reporting.
            // Sweep the handles regardless — a half-released scope is how one bad
            // request turns into an exhausted connection pool — but discard any
            // teardown failure rather than let it replace the original exception,
            // which is the only one that explains what went wrong.
            await container.DisposeScopeAsync().ConfigureAwait(false);
            throw;
        }

        var failures = await container.DisposeScopeAsync().ConfigureAwait(false);

        if (failures is null)
        {
            return result;
        }

        // The action SUCCEEDED and the teardown did not. Nothing above would ever
        // hear about it otherwise, and a Dispose that throws every time is a handle
        // leaking every time. ErrorStage wraps this stage, so raising reports it
        // through the notifiers with the action's correlation id attached.
        throw new AggregateException(
            $"Action [{descriptor.Name}] completed, but releasing its container failed. "
            + "Its bindings may be holding handles open.",
            failures);
    }

    private DependencyGraph Calculate(CompiledAction descriptor)
    {
        // An action's own requires[] plus the application's essentials. Combined
        // here rather than in the calculator so the calculator stays a pure
        // function of (domain, extras) and is trivially testable.
        var extras = descriptor.Requires.Count == 0 && _essentialDomains.Count == 0
            ? Array.Empty<string>()
            : descriptor.Requires.Concat(_essentialDomains).Distinct(StringComparer.Ordinal).ToArray();

        // An application-declared action has no module of its own, so there is no
        // owning domain to start the walk from — only the extras it asked for.
        return descriptor.IsApplicationAction
            ? _calculator.ResolveApplication(extras)
            : _calculator.Resolve(descriptor.Solves, extras);
    }
}
