using System;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Security;

namespace AlfacodeTeam.ServicePlatform.Pipelines.Actions.Stages;

/// <summary>
/// Runs the security gateway. Nothing past this point runs for a denied action.
/// </summary>
/// <remarks>
/// Positioned before resolution deliberately: a denial does not reveal whether the
/// action exists. The PHP kernel makes the same point about its 405-versus-404
/// choice — confirming that a path exists hands a prober free reconnaissance. The
/// desktop equivalent is a command palette: an unauthorised user should not be able
/// to enumerate the application's capabilities by watching which names come back
/// "forbidden" and which come back "unknown".
/// </remarks>
public sealed class SecurityStage : IActionStage
{
    private readonly SecurityGateway _gateway;

    public SecurityStage(SecurityGateway gateway)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _gateway = gateway;
    }

    /// <inheritdoc />
    public async ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(next);

        var verdict = await _gateway.InspectAsync(request, request.CancellationToken).ConfigureAwait(false);

        if (verdict.IsDenied)
        {
            return ActionResult.Failure(
                verdict.Status,
                new ActionError
                {
                    Code = verdict.Code,
                    Message = verdict.Reason,
                    CorrelationId = request.CorrelationId,
                    Layer = "security.gateway",
                });
        }

        // THE VERDICT REPLACES THE IDENTITY, it does not merely fill a gap.
        //
        // A host can put an identity on a request itself — DispatchAsync's third
        // argument exists for it — and that identity is an assertion by the caller,
        // not a credential. Where a gateway is authoritative (any layer installed)
        // an assertion the layers declined to vouch for must not reach the module
        // container, so it is replaced by the verdict's identity or by a guest.
        //
        // Only filling a null used to look like the careful choice and was the
        // escalation: OnDemandLoader binds request.Identity for every service to
        // resolve, so a caller-supplied Identity.AsAdmin() — "*" permission, every
        // HasPermission check satisfied — travelled straight through a gate that had
        // examined it and said nothing about it.
        if (_gateway.IsAuthoritative)
        {
            request = request.WithIdentity(verdict.Identity ?? Identity.Guest());
        }
        else if (verdict.Identity is not null)
        {
            request = request.WithIdentity(verdict.Identity);
        }

        return await next(request).ConfigureAwait(false);
    }
}
