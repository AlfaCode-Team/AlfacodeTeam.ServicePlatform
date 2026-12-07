using System;
using System.Collections.Generic;

namespace AlfacodeTeam.ServicePlatform.Manifest;

/// <summary>
/// One action a module offers, declared in its <c>module.json</c>.
/// </summary>
/// <remarks>
/// <para>
/// ACTIONS ARE DECLARED IN <c>module.json</c> AND NOWHERE ELSE. The PHP kernel
/// says the same about routes, and the reason survives the change of transport:
/// what the application can do is then readable without executing any of it, so
/// the boot compiler can check every handler, filter and dependency up front
/// instead of discovering a typo when a user clicks something.
/// </para>
/// <para>
/// The desktop counterpart of a route is a NAME, not a method and path. There is
/// no verb to carry (an action that creates and an action that reads are two
/// names), and no path grammar, so the typed-parameter machinery the PHP kernel
/// needs for <c>{id:num}</c> has no counterpart here: an action takes a typed
/// payload object, checked by the compiler.
/// </para>
/// </remarks>
public sealed record ActionDeclaration
{
    /// <summary>
    /// The action's unique name, conventionally <c>domain.verb</c> —
    /// <c>invoice.create</c>, <c>invoice.list</c>. This is what a window
    /// dispatches and what the compiled manifest is keyed by.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// <c>Controller@Method</c>. The type is resolved against the declaring
    /// module's assembly, so the short name is enough; a fully-qualified name
    /// also works.
    /// </summary>
    public required string Handler { get; init; }

    /// <summary>
    /// Filter aliases this action opts into (<c>auth</c>, <c>throttle:60,1</c>).
    /// Each must have been registered by some module's <c>Boot()</c>, or the
    /// pipeline refuses to build.
    /// </summary>
    public IReadOnlyList<string> Filters { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Extra module domains THIS action needs, beyond its module's own
    /// <c>requires[]</c>. The per-action alternative to making a module essential.
    /// </summary>
    public IReadOnlyList<string> Requires { get; init; } = Array.Empty<string>();

    /// <summary>A one-line description, for tooling that lists what the application can do.</summary>
    public string Description { get; init; } = string.Empty;
}

/// <summary>
/// An action the APPLICATION declares, rather than a module.
/// </summary>
/// <remarks>
/// <para>
/// The counterpart of the PHP kernel's project-layer routes in <c>proj.json</c>,
/// and the reason it is a separate type is that C# can do better here than JSON
/// can. A module's handler has to be a STRING (<c>"InvoiceController@Create"</c>),
/// because it is declared in a manifest the module ships; the application is
/// declaring its actions in its own bootstrap code, so it can name a
/// <see cref="Type"/> — and a renamed controller becomes a build error instead of
/// a startup failure.
/// </para>
/// <para>
/// APPLICATION ACTIONS WIN. They are compiled LAST, so one declaring a name a
/// module already declared overrides it. That is the same project-over-plugin rule
/// the PHP kernel applies to routes and views, and for the same reason: the
/// application deploying a module is the final authority on what it exposes, and
/// should not have to fork the module to change one screen.
/// </para>
/// <para>
/// THEY LOAD NO MODULES BY DEFAULT. An application action runs under the synthetic
/// application scope, whose dependency graph is empty. Name a module domain in
/// <see cref="Requires"/> to pull that module — and its own dependencies — into
/// this one action.
/// </para>
/// </remarks>
public sealed record ApplicationAction
{
    /// <summary>The action name, e.g. <c>app.dashboard</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The controller type. Compile-checked.</summary>
    public required Type Controller { get; init; }

    /// <summary>The handler method name on <see cref="Controller"/>.</summary>
    public required string Method { get; init; }

    /// <summary>Filter aliases this action opts into.</summary>
    public IReadOnlyList<string> Filters { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Module domains this one action needs. The per-action alternative to making
    /// a module essential for the whole application.
    /// </summary>
    public IReadOnlyList<string> Requires { get; init; } = Array.Empty<string>();

    /// <summary>A one-line description, for tooling.</summary>
    public string Description { get; init; } = string.Empty;
}

/// <summary>
/// A group of actions that share a name prefix, filters or dependencies.
/// </summary>
/// <remarks>
/// <para>
/// Say it once. A group states what would otherwise be repeated on every action
/// inside it, nests, and is expanded at BOOT into ordinary flat actions — so
/// grouping costs exactly nothing at dispatch time.
/// </para>
/// <para>
/// NOTHING SUBTRACTS. An inner group cannot strip a filter an outer group added;
/// removal is the application's prerogative and lives in the disable policy.
/// Filters merge and are de-duplicated BY ALIAS, so an action re-declaring
/// <c>throttle:5,1</c> REPLACES a group's <c>throttle:60,1</c> rather than
/// running the stage twice.
/// </para>
/// </remarks>
public sealed record ActionGroupDeclaration
{
    /// <summary>Prepended to each contained action's name. Concatenated outward-in.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Merged in FRONT of each contained action's own filters.</summary>
    public IReadOnlyList<string> Filters { get; init; } = Array.Empty<string>();

    /// <summary>Unioned with each contained action's own requires.</summary>
    public IReadOnlyList<string> Requires { get; init; } = Array.Empty<string>();

    /// <summary>Actions in this group.</summary>
    public IReadOnlyList<ActionDeclaration> Actions { get; init; } = Array.Empty<ActionDeclaration>();

    /// <summary>Nested groups.</summary>
    public IReadOnlyList<ActionGroupDeclaration> Groups { get; init; } = Array.Empty<ActionGroupDeclaration>();
}
