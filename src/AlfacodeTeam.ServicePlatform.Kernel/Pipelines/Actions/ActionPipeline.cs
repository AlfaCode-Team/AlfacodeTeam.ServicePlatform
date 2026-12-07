using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Error;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Loading;
using AlfacodeTeam.ServicePlatform.Manifest;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions.Stages;
using AlfacodeTeam.ServicePlatform.Security;

namespace AlfacodeTeam.ServicePlatform.Pipelines.Actions;

/// <summary>
/// Assembles and runs the action lifecycle. The application's one entry point
/// into its own behaviour.
/// </summary>
/// <remarks>
/// <para>
/// THE FIXED STAGES, IN ORDER:
/// </para>
/// <list type="number">
/// <item><description><c>CorrelationIdStage</c> — stamp an id. Outermost, so an error response carries it.</description></item>
/// <item><description><c>ErrorStage</c> — catch everything below, classify, report.</description></item>
/// <item><description><c>SecurityStage</c> — run the gateway. ↳ <c>AfterSecurity</c> hooks.</description></item>
/// <item><description><c>ResolveStage</c> — name → compiled action.</description></item>
/// <item><description><c>LoadStage</c> — dependency graph → per-action container. ↳ <c>AfterLoad</c> hooks.</description></item>
/// <item><description><c>FilterStage</c> — the action's declared filters. ↳ <c>AfterExecute</c> hooks.</description></item>
/// <item><description><c>ExecuteStage</c> — build the controller, call the handler. Terminal.</description></item>
/// </list>
/// <para>
/// BUILT ONCE, AT SEAL. Hooks and filter aliases are registered during module boot
/// and then the pipeline is sealed: the stage array is assembled, every declared
/// filter alias is checked, and nothing can change afterwards. A long-lived
/// desktop process should not be able to grow a pipeline stage at 4pm that the
/// actions dispatched at 9am did not run.
/// </para>
/// <para>
/// THE SINGLE UI RULE FOR CALLERS: <c>DispatchAsync</c> returns an
/// <see cref="ActionResult"/> and does not throw for a business failure. A window
/// binds to the result. It can still throw for a programming error — a dispatch
/// with the wrong payload type — because that is not a case a window can render.
/// </para>
/// </remarks>
public sealed class ActionPipeline
{
    private readonly SecurityGateway _gateway;
    private readonly CoreContainer _core;
    private readonly ErrorPipeline _errors;
    private readonly CompiledManifests _manifests;
    private readonly DependencyGraphCalculator _calculator;
    private readonly OnDemandLoader _loader;
    private readonly IReadOnlyList<string> _essentialDomains;
    private readonly FilterRegistry _filters = new();
    private readonly Dictionary<ActionHookSlot, List<HookRegistration>> _hooks = new()
    {
        [ActionHookSlot.AfterSecurity] = new List<HookRegistration>(),
        [ActionHookSlot.AfterLoad] = new List<HookRegistration>(),
        [ActionHookSlot.AfterExecute] = new List<HookRegistration>(),
    };

    private readonly object _buildLock = new();
    private IActionStage[]? _stages;
    private bool _sealed;

    public ActionPipeline(
        SecurityGateway gateway,
        CoreContainer core,
        ErrorPipeline errors,
        CompiledManifests manifests,
        OnDemandLoader loader,
        IReadOnlyList<string>? essentialDomains = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(core);
        ArgumentNullException.ThrowIfNull(errors);
        ArgumentNullException.ThrowIfNull(manifests);
        ArgumentNullException.ThrowIfNull(loader);

        _gateway = gateway;
        _core = core;
        _errors = errors;
        _manifests = manifests;
        _loader = loader;
        _calculator = new DependencyGraphCalculator(manifests);
        _essentialDomains = essentialDomains ?? Array.Empty<string>();
    }

    /// <param name="Sequence">
    /// Registration order within the slot, used to break a priority tie.
    /// </param>
    /// <remarks>
    /// The tie-break is not cosmetic. <see cref="List{T}.Sort(Comparison{T})"/> is
    /// an UNSTABLE sort, so two hooks registered at the same priority — which is
    /// the common case, since 50 is the default — could come out in either order,
    /// and the order they came out in could change when an unrelated third hook
    /// was added. Two stages at one priority are usually two stages whose author
    /// did not think order mattered; the ones where it does would have failed
    /// intermittently, in a different build.
    /// </remarks>
    private sealed record HookRegistration(
        ActionHookSlot Slot,
        Type StageType,
        int Priority,
        int Sequence);

    /// <summary>Monotonic counter giving each hook registration its sequence.</summary>
    private int _hookSequence;

    /// <summary>Every action this pipeline can dispatch.</summary>
    public IReadOnlyList<string> AvailableActions => _manifests.ActionNames();

    /// <summary>The filter alias registry.</summary>
    public FilterRegistry Filters => _filters;

    // ── Registration, from IModule.Boot ─────────────────────────────────────

    /// <summary>
    /// Insert a stage that runs on EVERY action.
    /// </summary>
    /// <param name="priority">
    /// Lower runs first. The convention, carried over from the PHP kernel:
    /// 1–9 kernel, 10–19 security, 40–59 feature, 80–99 observability.
    /// </param>
    /// <remarks>
    /// A global hook runs for every action and must GATE ITSELF — check whether it
    /// applies and call <c>next</c> unchanged when it does not. If it should only
    /// run for some actions, it wants <see cref="Filter(string, Type)"/> instead,
    /// and must not be registered both ways.
    /// </remarks>
    public void Hook(ActionHookSlot slot, Type stageType, int priority = 50)
    {
        ArgumentNullException.ThrowIfNull(stageType);
        AssertNotSealed($"Hook({slot}, {stageType.Name})");

        if (!typeof(IActionStage).IsAssignableFrom(stageType))
        {
            throw new ArgumentException(
                $"{stageType.FullName} is registered as a pipeline hook but does not implement "
                + $"{nameof(IActionStage)}.",
                nameof(stageType));
        }

        var registrations = _hooks[slot];

        if (registrations.Any(r => r.StageType == stageType))
        {
            // Registering the same stage twice in one slot would run it twice per
            // action. Treated as the no-op it was meant to be rather than as a
            // doubling, because the realistic cause is a module booted under two
            // configurations.
            return;
        }

        registrations.Add(new HookRegistration(slot, stageType, priority, _hookSequence++));

        // Priority first, then registration order — so the sort is total and the
        // result does not depend on the sort algorithm's stability.
        registrations.Sort(static (a, b) =>
        {
            var byPriority = a.Priority.CompareTo(b.Priority);
            return byPriority != 0 ? byPriority : a.Sequence.CompareTo(b.Sequence);
        });
    }

    /// <summary>Insert a stage that runs on every action.</summary>
    public void Hook<TStage>(ActionHookSlot slot, int priority = 50)
        where TStage : IActionStage =>
        Hook(slot, typeof(TStage), priority);

    /// <summary>
    /// Publish a filter alias. Actions opt in by naming it in <c>module.json</c>.
    /// </summary>
    public void Filter(string alias, Type stageType)
    {
        AssertNotSealed($"Filter({alias})");
        _filters.Register(alias, stageType);
    }

    /// <summary>Publish a filter alias.</summary>
    public void Filter<TStage>(string alias) where TStage : IActionStage =>
        Filter(alias, typeof(TStage));

    // ── Lifecycle ────────────────────────────────────────────────────────────

    /// <summary>
    /// Assemble and validate the pipeline. Called by the kernel once every module
    /// has booted; no hook or alias can be added afterwards.
    /// </summary>
    public void Seal()
    {
        lock (_buildLock)
        {
            if (_sealed)
            {
                return;
            }

            _stages = BuildStages();
            _sealed = true;
        }
    }

    /// <summary>Has the pipeline been sealed?</summary>
    public bool IsSealed => _sealed;

    // ── Dispatch ─────────────────────────────────────────────────────────────

    /// <summary>Dispatch an action.</summary>
    public ValueTask<ActionResult> DispatchAsync(
        string name,
        object? payload = null,
        Identity? identity = null,
        CancellationToken cancellationToken = default) =>
        DispatchAsync(ActionRequest.For(name, payload, identity, cancellationToken));

    /// <summary>Dispatch a prepared request.</summary>
    public ValueTask<ActionResult> DispatchAsync(ActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var stages = _stages;

        if (stages is null)
        {
            lock (_buildLock)
            {
                // A pipeline dispatched without having been sealed is a test
                // driving it directly. Build on demand rather than refusing: the
                // kernel always seals, so this path is only reached when nobody
                // is going to register anything else anyway.
                stages = _stages ??= BuildStages();
            }
        }

        return Invoke(stages, 0, request);
    }

    /// <summary>
    /// Run the stage at <paramref name="index"/>, giving it a continuation into
    /// the next.
    /// </summary>
    /// <remarks>
    /// INDEX-PASSING, NOT A SHARED CURSOR. The obvious implementation — and the
    /// PHP kernel's — captures a mutable position in a closure, which breaks the
    /// moment a stage calls <c>next</c> MORE THAN ONCE: the cursor has already
    /// advanced, so a retry filter would re-run the pipeline from wherever the
    /// first attempt finished rather than from itself. Passing the index makes
    /// each continuation independent, so retry and fan-out stages work.
    /// </remarks>
    private static ValueTask<ActionResult> Invoke(IActionStage[] stages, int index, ActionRequest request)
    {
        if (index >= stages.Length)
        {
            // Unreachable with the fixed stage list, because ExecuteStage is
            // terminal. Reaching it means a stage list was assembled without one.
            return ValueTask.FromResult(ActionResult.Failed(
                "The action pipeline ran to the end without a handler.",
                "kernel.pipeline_incomplete"));
        }

        return stages[index].HandleAsync(request, forwarded => Invoke(stages, index + 1, forwarded));
    }

    // ── Assembly ─────────────────────────────────────────────────────────────

    private IActionStage[] BuildStages()
    {
        AssertDeclaredFiltersAreRegistered();

        var stages = new List<IActionStage>(12)
        {
            new CorrelationIdStage(),
            new ErrorStage(_errors),
            new SecurityStage(_gateway),
        };

        stages.AddRange(Resolve(ActionHookSlot.AfterSecurity));

        stages.Add(new ResolveStage(_manifests));
        stages.Add(new LoadStage(_calculator, _loader, _essentialDomains));

        stages.AddRange(Resolve(ActionHookSlot.AfterLoad));

        stages.Add(new FilterStage(_filters, _core));

        // IN FRONT of ExecuteStage, which is terminal — see ExecuteStage's remarks.
        stages.AddRange(Resolve(ActionHookSlot.AfterExecute));

        stages.Add(new ExecuteStage());

        return stages.ToArray();
    }

    private IEnumerable<IActionStage> Resolve(ActionHookSlot slot) =>
        _hooks[slot].Select(registration =>
        {
            try
            {
                return (IActionStage)_core.Make(registration.StageType);
            }
            catch (Exception e)
            {
                throw new BootFailureException(
                    $"Could not construct the pipeline stage {registration.StageType.FullName} "
                    + $"registered at {slot}: {e.Message}\n"
                    + "A stage is built once, from the application-lifetime container, so it may only "
                    + "depend on ports and other application-lifetime services — not on anything a "
                    + "module binds per action.",
                    stage: nameof(ActionPipeline),
                    innerException: e);
            }
        }).ToArray();

    /// <summary>
    /// Every filter alias named by any action must have been registered.
    /// </summary>
    /// <remarks>
    /// Checked for the WHOLE action table, here, because this runs after module
    /// boot (the compiler cannot know the aliases yet) and before the first
    /// dispatch. It turns a failure on a screen nobody has opened yet into a
    /// startup failure that names the action — which on an installed desktop
    /// application is the difference between a bug report and a bug you never
    /// hear about.
    /// </remarks>
    private void AssertDeclaredFiltersAreRegistered()
    {
        var problems = new List<string>();

        foreach (var action in _manifests.Actions.Values)
        {
            foreach (var spec in action.Filters)
            {
                if (spec.Alias.Length > 0 && !_filters.Has(spec.Alias))
                {
                    problems.Add($"action [{action.Name}] declares filter [{spec.Alias}]");
                }
            }
        }

        if (problems.Count == 0)
        {
            return;
        }

        throw new BootFailureException(
            "Filter aliases are declared by actions but registered by no module:\n  "
            + string.Join("\n  ", problems) + "\n"
            + $"Registered aliases: {(_filters.Aliases.Count == 0 ? "(none)" : string.Join(", ", _filters.Aliases))}.\n"
            + "Register it with context.Actions.Filter(\"alias\", typeof(Stage)) in the module that "
            + "provides it, or remove it from the action.",
            stage: nameof(ActionPipeline));
    }

    private void AssertNotSealed(string operation)
    {
        if (!_sealed)
        {
            return;
        }

        throw new InvalidOperationException(
            $"ActionPipeline.{operation} was called after the pipeline was sealed.\n"
            + "Hooks and filter aliases are registered in IModule.Boot(), which runs once while the "
            + "kernel materializes. Adding one later would mean actions dispatched earlier in this "
            + "process ran a different pipeline from actions dispatched now.");
    }
}
