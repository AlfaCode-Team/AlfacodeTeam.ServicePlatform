using System;
using System.Collections.Generic;
using System.Linq;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Manifest;

namespace AlfacodeTeam.ServicePlatform.Loading;

/// <summary>
/// Works out which modules an action needs, from the compiled service graph.
/// </summary>
/// <remarks>
/// <para>
/// LOAD ONLY WHAT IS NEEDED is the architecture's second principle, and this is
/// where it is computed. An action's graph is its owning module's transitive
/// <c>requires[]</c>, plus anything the action itself declared, plus the
/// application's essential modules. Everything else in the application is never
/// registered for that action and costs nothing.
/// </para>
/// <para>
/// STATELESS. Every piece of traversal state is a local, so one calculator
/// instance serves the whole process and concurrent calls provably cannot
/// interfere. The PHP kernel notes the same property for the same reason; here it
/// matters more, because two windows really can dispatch two actions at the same
/// instant on two threads.
/// </para>
/// </remarks>
public sealed class DependencyGraphCalculator
{
    private readonly IReadOnlyDictionary<string, ServiceEntry> _services;

    public DependencyGraphCalculator(CompiledManifests manifests)
    {
        ArgumentNullException.ThrowIfNull(manifests);
        _services = manifests.Services;
    }

    /// <summary>
    /// Resolve the graph for a module domain, optionally seeding extra domains.
    /// </summary>
    /// <param name="domain">The owning module's domain, from the compiled action.</param>
    /// <param name="additional">
    /// Extra domains to pull into THIS graph: the action's own <c>requires[]</c>
    /// and the application's essential modules.
    /// </param>
    /// <remarks>
    /// The <paramref name="additional"/> parameter is what makes a per-action
    /// opt-in possible. An application-declared action has an EMPTY graph by
    /// design, so a thin host action loads nothing; naming a domain in that
    /// action's <c>requires[]</c> pulls that module — and its own transitive
    /// requirements — into that one action, rather than making it essential for
    /// every action in the application.
    /// </remarks>
    /// <exception cref="CircularDependencyException">A <c>requires[]</c> chain loops.</exception>
    /// <exception cref="KernelException">A domain is not in the compiled graph.</exception>
    public DependencyGraph Resolve(string domain, IReadOnlyList<string>? additional = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);

        var resolved = new Dictionary<string, ServiceEntry>(8, StringComparer.Ordinal);
        var resolving = new List<string>(8);

        Visit(domain, resolved, resolving);

        if (additional is not null)
        {
            foreach (var extra in additional)
            {
                // Each extra domain is resolved WITH its transitive requires, not
                // merely appended. The PHP kernel records what the shortcut cost:
                // an essential module seeded by name alone arrived without its own
                // database dependency, and failed with an unbound contract on
                // every action that had not pulled that dependency in by chance.
                Visit(extra, resolved, resolving);
            }
        }

        return new DependencyGraph(resolved.Values);
    }

    /// <summary>
    /// The graph for an application-declared action: empty, plus whatever it asked
    /// for.
    /// </summary>
    public DependencyGraph ResolveApplication(IReadOnlyList<string>? additional = null)
    {
        if (additional is null || additional.Count == 0)
        {
            return DependencyGraph.Empty;
        }

        var resolved = new Dictionary<string, ServiceEntry>(4, StringComparer.Ordinal);
        var resolving = new List<string>(4);

        foreach (var extra in additional)
        {
            Visit(extra, resolved, resolving);
        }

        return new DependencyGraph(resolved.Values);
    }

    private void Visit(string domain, Dictionary<string, ServiceEntry> resolved, List<string> resolving)
    {
        if (resolved.ContainsKey(domain))
        {
            return;
        }

        if (resolving.Contains(domain))
        {
            throw new CircularDependencyException(
                "Circular module dependency: "
                + string.Join(" -> ", resolving) + " -> " + domain
                + "\nTwo modules cannot require each other. The usual fix is that one of them should "
                + "depend on a contract the other publishes rather than on the module, or that the "
                + "shared part belongs in a third module both require.");
        }

        if (!_services.TryGetValue(domain, out var entry))
        {
            throw new KernelException(
                $"Module domain [{domain}] is not in the compiled service graph.",
                layer: "kernel.loading",
                context: new Dictionary<string, object?>(2)
                {
                    ["domain"] = domain,
                    ["known"] = string.Join(", ", _services.Keys.OrderBy(static k => k, StringComparer.Ordinal)),
                });
        }

        resolving.Add(domain);

        foreach (var dependency in entry.Requires)
        {
            Visit(dependency, resolved, resolving);
        }

        resolving.RemoveAt(resolving.Count - 1);

        // Added AFTER its dependencies, so insertion order is registration order.
        resolved[domain] = entry;
    }
}
