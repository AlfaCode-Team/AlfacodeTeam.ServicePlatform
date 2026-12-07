using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;
using AlfacodeTeam.ServicePlatform.Security.Contracts;

namespace AlfacodeTeam.ServicePlatform.Security;

/// <summary>
/// The pre-module security gate. Runs before any module is loaded, so a refused
/// action costs nothing but the checks that refused it.
/// </summary>
/// <remarks>
/// <para>
/// SECURITY BEFORE EVERYTHING is the first principle of this architecture, and
/// the gateway is where it is literally true: the dependency graph has not been
/// calculated, no module's <c>Register()</c> has run, and no service exists. A
/// denial here is the cheapest possible refusal.
/// </para>
/// <para>
/// IDENTITY FLOWS FORWARD. When a layer resolves an identity it is attached to
/// the request handed to LATER layers, so a layer that checks a role can run after
/// the one that authenticates. The last layer's resolution is returned on the
/// verdict rather than attached to a request copy nobody reads — the same
/// allocation the PHP kernel removed from its hot path, for the same reason.
/// </para>
/// <para>
/// THE GATEWAY IS THE ONLY AUTHORITY ON IDENTITY. <see cref="SecurityVerdict.Identity"/>
/// is set from a LAYER'S verdict and from nothing else. It is never read back off
/// the request, because a caller may put an identity on a request itself —
/// <c>DispatchAsync(name, payload, identity)</c> exists precisely so a host can —
/// and that identity is an ASSERTION, not a credential. Reading it back here would
/// have had the gateway counter-sign it: <c>Identity.AsAdmin()</c> carries the
/// <c>"*"</c> permission, so one line in any loaded module would have satisfied
/// every <c>HasPermission</c> check in the application. See
/// <see cref="IsAuthoritative"/> for how the stage completes the rule.
/// </para>
/// <para>
/// A LAYER THAT THROWS IS A BROKEN LAYER, AND IS TREATED AS ONE. The contract
/// says never throw; this gateway nevertheless catches, and converts the failure
/// into a <see cref="Exceptions.KernelException"/> — see
/// <c>BrokenLayer</c> below for why an exception and not a denial. The action is
/// refused either way: a check that could not complete has not passed.
/// </para>
/// </remarks>
public sealed class SecurityGateway
{
    private readonly ISecurityLayer[] _layers;

    public SecurityGateway(IEnumerable<ISecurityLayer>? layers = null)
    {
        _layers = layers?.Where(static layer => layer is not null).ToArray() ?? Array.Empty<ISecurityLayer>();
    }

    /// <summary>How many layers are installed. For diagnostics and tests.</summary>
    public int LayerCount => _layers.Length;

    /// <summary>
    /// Does this gateway decide who the caller is? True when at least one layer is
    /// installed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When it is true, <see cref="Pipelines.Actions.Stages.SecurityStage"/> REPLACES the request's identity
    /// with the verdict's — falling back to <see cref="Identity.Guest"/> rather than
    /// leaving whatever the caller supplied in place. An application that installs a
    /// layer has said "this is how callers are identified here", and an identity the
    /// layers declined to vouch for must not survive the gate.
    /// </para>
    /// <para>
    /// When it is false there is no authority to be the only one: the kernel ships no
    /// layers, and a single-user desktop tool that installs none is identifying its
    /// one user itself. The caller-supplied identity passes through untouched, which
    /// is the documented behaviour and not a hole — nothing authenticated it and
    /// nothing claims to have. The moment such an application grows accounts it
    /// installs a layer, and this flips to true with it.
    /// </para>
    /// </remarks>
    public bool IsAuthoritative => _layers.Length > 0;

    /// <summary>
    /// Run every layer in order, stopping at the first denial.
    /// </summary>
    public async ValueTask<SecurityVerdict> InspectAsync(
        ActionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_layers.Length == 0)
        {
            // No layers installed. Every action proceeds as a guest, which is the
            // correct default for a single-user desktop tool and the wrong one for
            // anything with accounts — so the kernel does not pick for you: it
            // ships no layers and the application declares what it needs.
            return SecurityVerdict.Allow();
        }

        // The identity a LAYER resolved, and nothing else. Tracked here rather than
        // read back off the request at the end, because the request may have arrived
        // carrying one the caller asserted. See the IsAuthoritative remarks.
        Identity? resolved = null;

        var last = _layers.Length - 1;

        for (var i = 0; i < _layers.Length; i++)
        {
            var layer = _layers[i];
            SecurityVerdict verdict;

            try
            {
                verdict = await layer.CheckAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The user cancelled. Not a security event.
                throw;
            }
            catch (Exception e)
            {
                throw BrokenLayer(layer, request, e);
            }

            if (verdict is null)
            {
                // A layer returning null is a broken layer. There is no verdict,
                // so nothing has been approved.
                throw BrokenLayer(layer, request, cause: null);
            }

            if (verdict.IsDenied)
            {
                return verdict;
            }

            var identity = verdict.Identity;
            if (identity is null)
            {
                continue;
            }

            resolved = identity;

            if (i == last)
            {
                // Nothing will read a request copy made here, so do not make one.
                return SecurityVerdict.AllowWith(identity);
            }

            request = request.WithIdentity(identity);
        }

        // Whatever the last identity-resolving LAYER produced, or nothing. A guest
        // resolution is still a resolution and is reported as one, so the stage can
        // tell "a layer said this caller is anonymous" from "no layer spoke".
        return resolved is null
            ? SecurityVerdict.Allow()
            : SecurityVerdict.AllowWith(resolved);
    }

    /// <summary>
    /// A layer that threw, or returned no verdict, is BROKEN — and that is an
    /// exception, not a verdict.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Returning a denial here looked right and was wrong in three separate ways,
    /// all of which this fixes.
    /// </para>
    /// <para>
    /// It LEAKED. A verdict's reason is published to the caller as the user-facing
    /// error message, so the layer's exception text went straight to the screen —
    /// and a layer that reads a keychain, a certificate store or a database can
    /// put a path, a host or a connection string in that text. Raising an
    /// exception routes it through the error classifier instead, which returns a
    /// fixed sentence and sends the detail to the notifiers.
    /// </para>
    /// <para>
    /// It WAS NOT LOGGED. The security stage turns a denial into a result and
    /// returns; nothing reports it. So a security layer could be crashing on every
    /// single action and the only symptom would be users saying they had lost
    /// access. The error stage reports every exception it catches.
    /// </para>
    /// <para>
    /// And it was MISLABELLED. A denial defaults to <c>Forbidden</c>, so a crashed
    /// layer read as "you do not have permission" — a sentence that sends the user
    /// to ask an administrator for a right they already have. A broken layer is a
    /// server fault and is reported as one.
    /// </para>
    /// <para>
    /// It still FAILS CLOSED: the exception propagates out of the gateway, so no
    /// module is loaded and the action never runs.
    /// </para>
    /// </remarks>
    private static KernelException BrokenLayer(ISecurityLayer layer, ActionRequest request, Exception? cause)
    {
        var what = cause is null
            ? "returned no verdict"
            : $"threw {cause.GetType().Name}";

        return new KernelException(
            $"Security layer {layer.GetType().FullName} {what} and could not reach a decision. "
            + "The action was refused.",
            layer: "security.gateway",
            context: new Dictionary<string, object?>(3)
            {
                ["security_layer"] = layer.GetType().FullName,
                ["action"] = request.Name,
                ["failure"] = cause?.Message,
            },
            innerException: cause);
    }
}
