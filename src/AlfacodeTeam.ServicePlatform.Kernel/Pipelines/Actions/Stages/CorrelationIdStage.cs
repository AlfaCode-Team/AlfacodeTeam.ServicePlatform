using System;
using System.Threading.Tasks;

namespace AlfacodeTeam.ServicePlatform.Pipelines.Actions.Stages;

/// <summary>
/// Stamps every action with an id, and stamps it onto the result on the way out.
/// </summary>
/// <remarks>
/// <para>
/// OUTERMOST, AND THE ORDER IS LOAD-BEARING. This runs before the error stage, not
/// after. The PHP kernel has the comment explaining what the other order cost: with
/// the error stage outermost, the request it held when it caught an exception was
/// the one from BEFORE the id was attached. Every error envelope's id was empty and
/// every error record carried a blank correlation — so the id existed on every
/// response EXCEPT the ones anyone would ever need it for.
/// </para>
/// <para>
/// Running first also means the error result travels back out THROUGH this stage,
/// which is what lets it stamp the id on a failure it did not generate.
/// </para>
/// <para>
/// What this gives up is the error stage catching an exception from this stage
/// itself. That is a format string and a <see cref="Guid"/>; if those fail the
/// process has larger problems than its error formatting.
/// </para>
/// <para>
/// AN EXISTING ID IS KEPT. An action dispatched from inside another action — a
/// handler that calls a second action, a notification click that re-enters the
/// pipeline — inherits the caller's id, so the whole chain appears under one id in
/// the log instead of as three unrelated failures.
/// </para>
/// </remarks>
public sealed class CorrelationIdStage : IActionStage
{
    /// <inheritdoc />
    public async ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(next);

        var correlationId = request.CorrelationId.Length > 0
            ? request.CorrelationId
            : Generate();

        var result = await next(request.WithCorrelationId(correlationId)).ConfigureAwait(false);

        return result.WithCorrelationId(correlationId);
    }

    /// <summary>
    /// A readable, sortable, short id: <c>20260130-4f2a9c18</c>.
    /// </summary>
    /// <remarks>
    /// Date first so a user reading it out of a dialog tells support WHEN without
    /// being asked, and so the log sorts usefully. Eight hex characters is ample
    /// for distinguishing actions within one day on one machine — this is a
    /// correlation handle, not a key, and a full GUID is something nobody will
    /// read over the phone.
    /// </remarks>
    public static string Generate() =>
        string.Concat(
            DateTime.UtcNow.ToString("yyyyMMdd"),
            "-",
            Guid.NewGuid().ToString("N")[..8]);
}
