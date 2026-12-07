using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Manifest;

namespace AlfacodeTeam.ServicePlatform.Pipelines.Actions.Stages;

/// <summary>
/// Runs the filters an action declared, as a nested onion around the handler.
/// </summary>
/// <remarks>
/// <para>
/// NESTED, NOT SEQUENTIAL. Each filter wraps the next, so the usual
/// before/after/around semantics hold: a filter can short-circuit, and a filter
/// can post-process the handler's result. Running them as a flat list before the
/// handler would give only "before", and a transaction filter or a retry filter
/// needs both sides.
/// </para>
/// <para>
/// LEFT TO RIGHT IN DECLARATION ORDER, so <c>"filters": ["auth", "throttle:60,1"]</c>
/// authenticates before it rate-limits — which is what you want, because an
/// unauthenticated caller should not be able to consume someone else's quota.
/// </para>
/// <para>
/// THE FILTER'S OWN ARGUMENTS REACH IT THROUGH THE REQUEST, under
/// <see cref="FilterSpecAttribute"/>. A stage instance is shared by every action
/// that declares it, so its per-action configuration cannot be a field — a stage
/// that stored "my limit is 60" would apply 60 to the next action that asked for
/// 10.
/// </para>
/// </remarks>
public sealed class FilterStage : IActionStage
{
    /// <summary>
    /// The request attribute carrying the <see cref="FilterSpec"/> for the filter
    /// currently running.
    /// </summary>
    public const string FilterSpecAttribute = "kernel.filter_spec";

    private readonly FilterRegistry _registry;
    private readonly CoreContainer _core;
    private readonly ConcurrentDictionary<Type, IActionStage> _stages = new();

    public FilterStage(FilterRegistry registry, CoreContainer core)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(core);

        _registry = registry;
        _core = core;
    }

    /// <inheritdoc />
    public ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(next);

        var descriptor = request.RequireDescriptor();

        if (descriptor.Filters.Count == 0)
        {
            return next(request);
        }

        // Built from the inside out, so the first-declared filter ends up
        // outermost and therefore runs first.
        var chain = next;

        for (var i = descriptor.Filters.Count - 1; i >= 0; i--)
        {
            var spec = descriptor.Filters[i];
            var inner = chain;
            var stage = StageFor(spec);

            chain = req => stage.HandleAsync(req.WithAttribute(FilterSpecAttribute, spec), inner);
        }

        return chain(request);
    }

    private IActionStage StageFor(FilterSpec spec)
    {
        var stageType = _registry.StageFor(spec.Alias)
            ?? throw new KernelException(
                $"Filter alias [{spec.Alias}] is not registered.\n"
                + $"Registered aliases: {(_registry.Aliases.Count == 0 ? "(none)" : string.Join(", ", _registry.Aliases))}.\n"
                + "Register it with context.Actions.Filter(...) in the module that provides it.",
                layer: "kernel.filters");

        // Cached: a stage is shared by every action that declares it, and building
        // one per dispatch would also build its dependencies per dispatch. Safe
        // because a stage holds no per-action state by contract — the per-action
        // part travels on the request.
        return _stages.GetOrAdd(stageType, type => (IActionStage)_core.Make(type));
    }

    /// <summary>
    /// The spec for the filter currently running, read by that filter.
    /// </summary>
    /// <remarks>
    /// Returns <c>null</c> when the stage was NOT invoked as a declarative filter —
    /// which is how a stage registered as a global hook can tell the difference and
    /// fall back to its application-wide configuration.
    /// </remarks>
    public static FilterSpec? SpecFor(ActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Attribute<FilterSpec>(FilterSpecAttribute);
    }
}
