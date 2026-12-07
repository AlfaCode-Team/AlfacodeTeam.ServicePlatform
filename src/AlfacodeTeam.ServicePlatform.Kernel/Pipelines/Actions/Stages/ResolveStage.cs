using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Manifest;

namespace AlfacodeTeam.ServicePlatform.Pipelines.Actions.Stages;

/// <summary>
/// Looks the action name up in the compiled manifest.
/// </summary>
/// <remarks>
/// <para>
/// A dictionary lookup, because everything expensive about resolution happened at
/// boot: the controller type was found, the method located, the handler string
/// split and the filter arguments parsed. The PHP kernel has to match a method and
/// a path against a compiled regex index; a desktop action has a name, so there is
/// nothing to match.
/// </para>
/// <para>
/// AN UNKNOWN NAME IS A DEVELOPER ERROR, AND THE MESSAGE SAYS SO. It cannot be
/// caused by a user: actions are dispatched from code, so an unknown one means a
/// typo or a module that is not registered. The suggestion list below is for that
/// reader.
/// </para>
/// <para>
/// IT DOES NOT NAME ALTERNATIVES TO AN UNAUTHENTICATED CALLER, because the
/// security stage has already run and a denied action never reaches here.
/// </para>
/// </remarks>
public sealed class ResolveStage : IActionStage
{
    private readonly IReadOnlyDictionary<string, CompiledAction> _actions;

    public ResolveStage(CompiledManifests manifests)
    {
        ArgumentNullException.ThrowIfNull(manifests);
        _actions = manifests.Actions;
    }

    /// <inheritdoc />
    public ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(next);

        if (!_actions.TryGetValue(request.Name, out var descriptor))
        {
            return ValueTask.FromResult(ActionResult.Failure(
                ActionStatus.NotFound,
                new ActionError
                {
                    Code = "action.unknown",
                    Message = $"No action named [{request.Name}] is registered.",
                    CorrelationId = request.CorrelationId,
                    Layer = "kernel.resolve",
                    Fields = Suggestions(request.Name),
                }));
        }

        return next(request.WithDescriptor(descriptor));
    }

    /// <summary>
    /// Names that look like what was asked for, to put in the failure.
    /// </summary>
    /// <remarks>
    /// Cheap prefix and substring matching, not edit distance: the realistic
    /// mistakes are a missing prefix (<c>create</c> for <c>invoice.create</c>) and
    /// a wrong verb (<c>invoice.add</c> for <c>invoice.create</c>), and both of
    /// those are caught by matching on either side of the dot.
    /// </remarks>
    private IReadOnlyDictionary<string, string> Suggestions(string requested)
    {
        var parts = requested.Split('.', StringSplitOptions.RemoveEmptyEntries);

        var near = _actions.Keys
            .Where(name => parts.Any(part =>
                name.Contains(part, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(static name => name, StringComparer.Ordinal)
            .Take(5)
            .ToArray();

        if (near.Length == 0)
        {
            return new Dictionary<string, string>(1)
            {
                ["registered"] = _actions.Count == 0
                    ? "No actions are registered at all — check that the module is in WithModules(...)."
                    : $"{_actions.Count} actions are registered, none resembling this name.",
            };
        }

        return new Dictionary<string, string>(1)
        {
            ["did_you_mean"] = string.Join(", ", near),
        };
    }
}
