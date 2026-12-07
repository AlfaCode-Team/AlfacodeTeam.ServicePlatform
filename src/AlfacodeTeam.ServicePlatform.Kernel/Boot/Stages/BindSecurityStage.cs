using System;
using System.Collections.Generic;
using System.Linq;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Security.Contracts;

namespace AlfacodeTeam.ServicePlatform.Boot.Stages;

/// <summary>
/// Validates the security layers before any action can run.
/// </summary>
/// <remarks>
/// <para>
/// A thin stage, deliberately: there is very little that CAN be checked about a
/// security layer at startup without running it, and running it would mean
/// inspecting a fabricated action — which is how a validation stage ends up
/// authenticating a request nobody made.
/// </para>
/// <para>
/// So it checks the two things that are checkable and are both real mistakes: a
/// null in the layer list, and the same layer type installed twice. The second
/// matters more than it looks. Two copies of an authentication layer means the
/// credential is verified twice per action; two copies of a layer that COUNTS
/// anything — failed attempts, a rate window — means every action is counted
/// twice, so a five-attempt lockout triggers on the third try and the bug reads
/// as a user mistyping their password.
/// </para>
/// <para>
/// WHAT IT DOES NOT DO IS WARN ABOUT AN EMPTY LIST. A single-user desktop tool
/// with no accounts legitimately installs no layers, and a kernel that complained
/// would be wrong for the simplest application it supports. The gateway's
/// behaviour with no layers is documented where it is implemented: every action
/// proceeds as a guest.
/// </para>
/// </remarks>
public sealed class BindSecurityStage : IBootStage
{
    /// <inheritdoc />
    public string Name => "bind-security";

    /// <inheritdoc />
    public void Run(BootContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var layers = context.SecurityLayers;

        for (var i = 0; i < layers.Count; i++)
        {
            if (layers[i] is null)
            {
                throw new BootException(
                    $"Security layer at position {i} is null. The gateway runs layers in order and a "
                    + "null would either be skipped — silently removing a check somebody installed — or "
                    + "throw on the first action. Remove it from WithSecurity(...).");
            }
        }

        var duplicates = layers
            .Where(static layer => layer is not null)
            .GroupBy(static layer => layer.GetType())
            .Where(static group => group.Count() > 1)
            .Select(static group => $"{group.Key.Name} is installed {group.Count()} times")
            .ToArray();

        if (duplicates.Length > 0)
        {
            throw new BootException(
                "The same security layer is installed more than once:\n  "
                + string.Join("\n  ", duplicates)
                + "\n\nEvery layer would run on every action. For a layer that verifies a credential "
                + "that is wasted work; for a layer that COUNTS anything — attempts, a rate window — it "
                + "doubles the count, so a limit of five triggers on the third attempt.\n"
                + "WithSecurity(...) APPENDS, so calling it twice with the same layer installs it twice.");
        }

        // Hand the port-aware layers their dependencies. Done here rather than in
        // each layer's constructor because layers are built in the application's
        // bootstrap, before the container exists — and done with the SAME
        // container every module resolves from, so a layer's cache and logger are
        // the application's, not a second set nobody configured.
        foreach (var layer in layers.OfType<IPortAwareLayer>())
        {
            layer.UsePorts(context.Core);
        }
    }
}
