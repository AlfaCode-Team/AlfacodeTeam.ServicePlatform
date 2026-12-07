using System;
using System.Collections.Generic;
using System.Linq;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Manifest;

namespace AlfacodeTeam.ServicePlatform.Boot.Stages;

/// <summary>
/// Refuses a configuration where two modules claim the same domain.
/// </summary>
/// <remarks>
/// <para>
/// ONE MODULE, ONE DOMAIN is the architecture's third principle, and a domain is
/// the key everything else is addressed by: <c>requires[]</c> names a domain, the
/// dependency graph is keyed by domain, a container scope IS a domain. Two modules
/// sharing one would mean a <c>requires["invoice.generation"]</c> resolving to
/// whichever module registered last, and a <c>BindInternal</c> in one of them
/// being reachable from the other — because they would share a scope.
/// </para>
/// <para>
/// So this is not a tidiness check. It is the check that makes scope isolation
/// mean anything, and it must run before the service graph is built.
/// </para>
/// </remarks>
public sealed class DetectConflictsStage : IBootStage
{
    /// <inheritdoc />
    public string Name => "detect-conflicts";

    /// <inheritdoc />
    public void Run(BootContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var claims = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var unnamed = new List<string>();

        foreach (var moduleType in context.ModuleTypes)
        {
            var manifest = context.ManifestFor(moduleType);

            if (string.IsNullOrWhiteSpace(manifest.Solves))
            {
                unnamed.Add(moduleType.FullName ?? moduleType.Name);
                continue;
            }

            if (string.Equals(manifest.Solves, KernelScopes.Application, StringComparison.Ordinal))
            {
                throw new BootException(
                    $"Module {moduleType.FullName} claims the domain [{KernelScopes.Application}], which "
                    + "the kernel reserves for actions the application declares itself. Choose a domain "
                    + "naming what the module does, such as \"invoice.generation\".");
            }

            if (!claims.TryGetValue(manifest.Solves, out var claimants))
            {
                claimants = new List<string>(2);
                claims[manifest.Solves] = claimants;
            }

            claimants.Add($"{moduleType.FullName} ({manifest.Source})");
        }

        if (unnamed.Count > 0)
        {
            throw new BootException(
                "These modules declare no \"solves\" domain:\n  "
                + string.Join("\n  ", unnamed)
                + "\nEvery module owns exactly one domain, and it is how other modules reach it.");
        }

        var conflicts = claims.Where(static pair => pair.Value.Count > 1).ToArray();

        if (conflicts.Length == 0)
        {
            return;
        }

        var message = new System.Text.StringBuilder(512);
        message.AppendLine("Two or more modules claim the same domain:");

        foreach (var conflict in conflicts.OrderBy(static c => c.Key, StringComparer.Ordinal))
        {
            message.AppendLine().Append("  [").Append(conflict.Key).AppendLine("] is claimed by:");
            foreach (var claimant in conflict.Value)
            {
                message.Append("    - ").AppendLine(claimant);
            }
        }

        message
            .AppendLine()
            .AppendLine("A domain is the key the dependency graph, requires[] and container scopes all use, "
                + "so two modules sharing one would share a scope — making each module's internal bindings "
                + "reachable from the other.")
            .Append("Give one of them a different domain, or register only one of them.");

        throw new BootException(message.ToString());
    }
}
