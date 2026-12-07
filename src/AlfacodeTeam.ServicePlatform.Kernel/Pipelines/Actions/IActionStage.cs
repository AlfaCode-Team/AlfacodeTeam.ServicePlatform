using System.Threading.Tasks;

namespace AlfacodeTeam.ServicePlatform.Pipelines.Actions;

/// <summary>Calls the rest of the pipeline.</summary>
public delegate ValueTask<ActionResult> ActionDelegate(ActionRequest request);

/// <summary>
/// One step in the action pipeline.
/// </summary>
/// <remarks>
/// <para>
/// AN ONION, NOT A LIST. A stage receives the request, may replace it, calls
/// <c>next</c>, and may post-process the result on the way back out.
/// That is what lets one mechanism express "before", "after" and "around" without
/// three kinds of hook.
/// </para>
/// <para>
/// A STAGE HOLDS NO PER-ACTION STATE. Stages are built once, when the pipeline is
/// assembled, and shared by every action for the life of the process — including
/// by two actions running concurrently on two threads. A field written during one
/// action is visible to the next. Per-action values go on the request, which is
/// immutable and therefore safe to pass around.
/// </para>
/// <para>
/// THE CANCELLATION TOKEN IS ON THE REQUEST, not a second parameter. One token, in
/// one place, so a stage cannot pass the wrong one down — which is the usual way a
/// cancellable pipeline turns out to have one stage that ignores cancellation.
/// </para>
/// </remarks>
public interface IActionStage
{
    /// <summary>Handle the action, calling <paramref name="next"/> to continue.</summary>
    ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next);
}

/// <summary>Where a module-registered stage is inserted.</summary>
/// <remarks>
/// The slot determines what the stage can SEE, and that is the whole reason to
/// choose one:
/// <list type="bullet">
/// <item><description>
/// <see cref="AfterSecurity"/> — the identity is resolved. No action descriptor,
/// no container, no modules. For cross-cutting checks that need to know only who
/// is asking.
/// </description></item>
/// <item><description>
/// <see cref="AfterLoad"/> — the descriptor and the per-action container exist, so
/// module services can be resolved. The usual slot.
/// </description></item>
/// <item><description>
/// <see cref="AfterExecute"/> — runs BEFORE the execute stage in the list and
/// receives the handler's result on the way back out, which is what "after
/// execute" means in an onion. Use it to post-process a result.
/// </description></item>
/// </list>
/// </remarks>
public enum ActionHookSlot
{
    /// <summary>After the security gateway; before the action is resolved.</summary>
    AfterSecurity = 0,

    /// <summary>After modules are loaded; before filters and the handler.</summary>
    AfterLoad = 1,

    /// <summary>Wrapping the handler, so it sees the result.</summary>
    AfterExecute = 2,
}
