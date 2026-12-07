using System;
using System.Collections.Generic;
using System.Linq;
using AlfacodeTeam.ServicePlatform.Manifest;

namespace AlfacodeTeam.ServicePlatform.Loading;

/// <summary>
/// The modules one action needs, in the order they must be registered.
/// </summary>
/// <remarks>
/// <para>
/// ORDER IS DEPENDENCY ORDER. The calculator does a post-order walk, so a module
/// appears after everything it requires. That matters because a module's
/// <c>Register()</c> may resolve a contract another module published, and
/// resolving a binding that does not exist yet is the failure this ordering
/// prevents.
/// </para>
/// <para>
/// Immutable, and memoised per action name by the load stage: the graph for a
/// given action cannot change while the process runs, because the manifests are
/// compiled once at launch.
/// </para>
/// </remarks>
public sealed class DependencyGraph
{
    private readonly ServiceEntry[] _ordered;

    internal DependencyGraph(IEnumerable<ServiceEntry> orderedEntries)
    {
        _ordered = orderedEntries.ToArray();
    }

    /// <summary>The modules, in registration order.</summary>
    public IReadOnlyList<ServiceEntry> Modules => _ordered;

    /// <summary>The module domains, in registration order.</summary>
    public IReadOnlyList<string> Domains => _ordered.Select(static e => e.Domain).ToArray();

    /// <summary>How many modules this action loads.</summary>
    public int Count => _ordered.Length;

    /// <summary>An entry by domain, or <c>null</c>.</summary>
    public ServiceEntry? Entry(string domain) =>
        _ordered.FirstOrDefault(e => string.Equals(e.Domain, domain, StringComparison.Ordinal));

    /// <summary>Does this graph include the domain?</summary>
    public bool Includes(string domain) => Entry(domain) is not null;

    /// <summary>An empty graph. What an application-declared action gets by default.</summary>
    public static DependencyGraph Empty { get; } = new(Array.Empty<ServiceEntry>());

    public override string ToString() =>
        _ordered.Length == 0 ? "DependencyGraph(empty)" : "DependencyGraph(" + string.Join(" -> ", Domains) + ")";
}
