using System;
using System.Collections.Generic;
using System.Linq;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Manifest;

namespace AlfacodeTeam.ServicePlatform.Boot.Stages;

/// <summary>
/// Builds the service graph, validating every <c>requires[]</c> entry and refusing
/// any cycle.
/// </summary>
/// <remarks>
/// <para>
/// AN UNKNOWN <c>requires[]</c> ENTRY FAILS THE BOOT. The tempting alternative —
/// drop it and carry on — is what the PHP kernel used to do, and it records the
/// consequence: a typo'd domain, or a module missing from the registration list,
/// surfaced only as an unbound-contract error deep inside an unrelated feature at
/// request time. Here the failure names the module, the entry and every domain
/// that WOULD have worked.
/// </para>
/// <para>
/// PORTS DO NOT BELONG IN <c>requires[]</c>. A port resolves from the
/// application-lifetime container and is available to every module, so there is
/// nothing to load for one. An entry that looks like a type name rather than a
/// domain gets a message saying so, because that is the mistake people actually
/// make.
/// </para>
/// <para>
/// CYCLES ARE DETECTED HERE, not left to the first dispatch that walks into one.
/// The graph calculator would also catch it, but only for an action that happened
/// to touch the cycle — so a cyclic pair of modules nobody has exercised yet would
/// ship.
/// </para>
/// </remarks>
public sealed class CompileServiceManifestStage : IBootStage
{
    /// <inheritdoc />
    public string Name => "compile-service-graph";

    /// <inheritdoc />
    public void Run(BootContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var known = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var moduleType in context.ModuleTypes)
        {
            var manifest = context.ManifestFor(moduleType);
            known[manifest.Solves] = manifest.Name;
        }

        var unknown = new List<string>();

        foreach (var moduleType in context.ModuleTypes)
        {
            var manifest = context.ManifestFor(moduleType);
            var requires = new List<string>(manifest.Requires.Count);

            foreach (var dependency in manifest.Requires)
            {
                if (known.ContainsKey(dependency))
                {
                    requires.Add(dependency);
                    continue;
                }

                unknown.Add(Describe(manifest.Name, dependency, manifest.Source));
            }

            context.Services[manifest.Solves] = new ServiceEntry
            {
                Domain = manifest.Solves,
                Name = manifest.Name,
                ModuleType = moduleType,
                Requires = requires,
                Exposes = manifest.Exposes,
            };
        }

        if (unknown.Count > 0)
        {
            throw new BootException(
                "Modules require domains that no registered module solves:\n  "
                + string.Join("\n  ", unknown)
                + "\n\nRegistered domains: "
                + (known.Count == 0 ? "(none)" : string.Join(", ", known.Keys.OrderBy(static k => k, StringComparer.Ordinal)))
                + "\nFix the spelling, or add the module that solves the domain to "
                + "Kernel.Configure().WithModules(...).");
        }

        // The synthetic application scope, present only when the application
        // declares actions of its own. No module, no requires — so its dependency
        // graph is empty and an application action loads nothing it did not ask
        // for by name.
        if (context.ApplicationActions.Count > 0)
        {
            context.Services[KernelScopes.Application] = new ServiceEntry
            {
                Domain = KernelScopes.Application,
                Name = "application",
                ModuleType = null,
                Requires = Array.Empty<string>(),
                Exposes = Array.Empty<string>(),
            };
        }

        AssertNoCycles(context);
        AssertEssentialsAreRegistered(context);
    }

    private static string Describe(string moduleName, string dependency, string source)
    {
        var looksLikeAType =
            dependency.StartsWith('I') && dependency.Length > 1 && char.IsUpper(dependency[1])
            || dependency.EndsWith("Port", StringComparison.Ordinal)
            || dependency.EndsWith("Contract", StringComparison.Ordinal)
            || dependency.EndsWith("Service", StringComparison.Ordinal);

        var hint = looksLikeAType
            ? "  ← that looks like a TYPE name. requires[] holds module DOMAINS (\"invoice.generation\"), "
              + "not contracts or ports. A port needs no entry at all: it resolves from the "
              + "application-lifetime container in every module."
            : string.Empty;

        return $"[{moduleName}] requires \"{dependency}\" ({source}){hint}";
    }

    /// <summary>
    /// Walk every module's dependencies, failing on the first cycle with the full
    /// path.
    /// </summary>
    private static void AssertNoCycles(BootContext context)
    {
        var settled = new HashSet<string>(StringComparer.Ordinal);

        foreach (var domain in context.Services.Keys)
        {
            Visit(domain, context.Services, settled, new List<string>(8));
        }

        static void Visit(
            string domain,
            IReadOnlyDictionary<string, ServiceEntry> services,
            HashSet<string> settled,
            List<string> path)
        {
            if (settled.Contains(domain))
            {
                return;
            }

            if (path.Contains(domain))
            {
                throw new BootException(
                    "Modules depend on each other in a cycle:\n  "
                    + string.Join(" -> ", path) + " -> " + domain
                    + "\n\nOne of them must stop requiring the other. Usually that means the shared part "
                    + "belongs in a third module both require, or that one of them should depend on a "
                    + "contract the other publishes rather than on the module itself.");
            }

            path.Add(domain);

            if (services.TryGetValue(domain, out var entry))
            {
                foreach (var dependency in entry.Requires)
                {
                    Visit(dependency, services, settled, path);
                }
            }

            path.RemoveAt(path.Count - 1);
            settled.Add(domain);
        }
    }

    /// <summary>
    /// Every essential module must actually be registered.
    /// </summary>
    /// <remarks>
    /// An essential module is loaded into EVERY action's container, so one that is
    /// silently absent is the worst possible failure mode: the application runs,
    /// and every action is missing the cross-cutting infrastructure the author
    /// believed was global. The PHP kernel fails the boot on an unresolvable
    /// essential for the same reason.
    /// </remarks>
    private static void AssertEssentialsAreRegistered(BootContext context)
    {
        var registered = new HashSet<Type>(context.ModuleTypes);

        var absent = context.EssentialModules
            .Where(type => !registered.Contains(type))
            .Select(static type => type.FullName ?? type.Name)
            .ToArray();

        if (absent.Length == 0)
        {
            return;
        }

        throw new BootException(
            "These modules are declared essential but are not registered:\n  "
            + string.Join("\n  ", absent)
            + "\n\nAn essential module is loaded into every action, so one that is absent means every "
            + "action silently lacks the infrastructure it was meant to provide. Add it to "
            + "WithModules(...) as well as WithEssentialModules(...).");
    }
}
