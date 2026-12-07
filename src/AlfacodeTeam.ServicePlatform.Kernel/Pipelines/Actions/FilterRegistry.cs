using System;
using System.Collections.Generic;
using System.Linq;

namespace AlfacodeTeam.ServicePlatform.Pipelines.Actions;

/// <summary>
/// Maps filter aliases to stages. Actions opt into a filter by NAME in
/// <c>module.json</c>.
/// </summary>
/// <remarks>
/// <para>
/// WHY A NAME AND NOT A TYPE. An action's filters are declared in its manifest,
/// which is JSON and cannot hold a <see cref="Type"/>. That indirection is worth
/// the alias registry because it is what lets a module declare
/// <c>"filters": ["auth"]</c> without taking a compile-time dependency on whatever
/// module implements authentication — so the authorization module can be swapped,
/// or absent, without touching a single manifest.
/// </para>
/// <para>
/// THE REGISTRY IS SHARED, NOT OWNED. Any module publishes an alias from its
/// <c>Boot()</c>. There is no privileged security module.
/// </para>
/// <para>
/// A STAGE IS WIRED THROUGH EXACTLY ONE MECHANISM — a global hook OR a filter
/// alias, never both. Registered as both, it runs twice per action: a rate limiter
/// double-counts, an audit log writes two rows, and a retry wrapper retries the
/// retries. The two are for different things: a hook is always-on cross-cutting
/// work that gates itself, a filter is opt-in per action.
/// </para>
/// </remarks>
public sealed class FilterRegistry
{
    private readonly Dictionary<string, Type> _aliases = new(16, StringComparer.Ordinal);

    /// <summary>
    /// Publish an alias.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The alias is already bound to a DIFFERENT stage.
    /// </exception>
    /// <remarks>
    /// Re-registering the SAME type is allowed and is a no-op, so a module booted
    /// in two configurations does not fail. Two modules claiming one alias for two
    /// different stages is a conflict the kernel refuses to resolve: whichever won
    /// would depend on module order, and the losing module's actions would be
    /// filtered by a stage their author never saw.
    /// </remarks>
    public void Register(string alias, Type stageType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);
        ArgumentNullException.ThrowIfNull(stageType);

        if (!typeof(IActionStage).IsAssignableFrom(stageType))
        {
            throw new ArgumentException(
                $"Filter alias [{alias}] is bound to {stageType.FullName}, which does not implement "
                + $"{nameof(IActionStage)}.",
                nameof(stageType));
        }

        if (alias.Contains(':', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Filter alias [{alias}] contains a colon, which separates an alias from its arguments "
                + "in a manifest (\"throttle:60,1\"). Register the alias alone.",
                nameof(alias));
        }

        if (_aliases.TryGetValue(alias, out var existing))
        {
            if (existing == stageType)
            {
                return;
            }

            throw new InvalidOperationException(
                $"Filter alias [{alias}] is already registered to {existing.FullName} and cannot be "
                + $"re-bound to {stageType.FullName}.\n"
                + "Two modules are claiming the same alias. Whichever won would depend on module order, "
                + "so rename one of them — the actions that declared it are expecting a specific stage.");
        }

        _aliases[alias] = stageType;
    }

    /// <summary>Publish an alias.</summary>
    public void Register<TStage>(string alias) where TStage : IActionStage =>
        Register(alias, typeof(TStage));

    /// <summary>Is the alias registered?</summary>
    public bool Has(string alias) => _aliases.ContainsKey(alias);

    /// <summary>The stage for an alias, or <c>null</c>.</summary>
    public Type? StageFor(string alias) => _aliases.TryGetValue(alias, out var type) ? type : null;

    /// <summary>Every registered alias, sorted. Used in the "unknown filter" message.</summary>
    public IReadOnlyList<string> Aliases =>
        _aliases.Keys.OrderBy(static a => a, StringComparer.Ordinal).ToArray();
}
