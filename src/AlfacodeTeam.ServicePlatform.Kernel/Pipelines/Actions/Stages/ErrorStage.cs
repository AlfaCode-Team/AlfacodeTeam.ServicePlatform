using System;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Error;

namespace AlfacodeTeam.ServicePlatform.Pipelines.Actions.Stages;

/// <summary>
/// Catches everything the rest of the pipeline throws and turns it into a result.
/// </summary>
/// <remarks>
/// <para>
/// THIS IS WHY A HANDLER MAY THROW. Services, repositories and gateways signal
/// failure the natural way, and this one place converts that into the single
/// result type a UI binds to. Without it, every window would need its own
/// try/catch, and the ones that forgot would crash the application — which on the
/// desktop means the user loses whatever they had open.
/// </para>
/// <para>
/// CANCELLATION IS NOT A FAILURE, AND IS NOT REPORTED AS ONE. A user closing a
/// dialog mid-query must not write a critical error to the log. It is still
/// converted to a result rather than rethrown, because the caller is a UI that
/// asked for a result — but it goes to no notifier.
/// </para>
/// <para>
/// IT NEVER THROWS, INCLUDING WHEN REPORTING THROWS. A failure in the error
/// pipeline must not replace the failure being reported: the user would see a
/// message about logging instead of a message about what they were doing.
/// </para>
/// </remarks>
public sealed class ErrorStage : IActionStage
{
    private readonly ErrorPipeline _errors;

    public ErrorStage(ErrorPipeline errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        _errors = errors;
    }

    /// <inheritdoc />
    public async ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(next);

        try
        {
            return await next(request).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.CancellationToken.IsCancellationRequested)
        {
            // The user cancelled. An ordinary outcome, reported to nobody.
            return ActionResult.Cancelled();
        }
        catch (Exception exception)
        {
            var (result, context) = ErrorClassifier.Describe(exception, request);

            try
            {
                // CancellationToken.None: the action's token may be exactly what
                // fired, and a report abandoned because of it is the record of the
                // failure, lost.
                await _errors.ReportAsync(context, System.Threading.CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The error pipeline already isolates its notifiers, so reaching
                // here means something in the pipeline itself broke. The
                // classified result below is still correct and still worth
                // returning — it is the only thing the user is going to see.
            }

            return result;
        }
    }
}
