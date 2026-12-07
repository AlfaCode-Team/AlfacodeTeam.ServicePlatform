using System;
using System.Collections.Generic;

namespace AlfacodeTeam.ServicePlatform.Manifest;

/// <summary>
/// A module's <c>module.json</c>, parsed. The single source of truth the kernel
/// reads to boot.
/// </summary>
/// <remarks>
/// <para>
/// THE KERNEL READS THE MANIFEST, NOT THE PROVIDER. Boot never instantiates a
/// module to find out what it needs — it reads this. That keeps boot free of
/// side effects, lets the compiler check a module that could not yet be
/// constructed, and means the answer to "what does this application do" is a
/// file you can read rather than a program you must run.
/// </para>
/// <para>
/// <c>IModule.Solves</c>, <c>Requires</c> and <c>Exposes</c> mirror this file and
/// are DOCUMENTATION. Where they disagree, the manifest wins, because the
/// manifest is what the kernel actually read — and
/// <c>DetectManifestDriftStage</c> fails the boot rather than letting the two
/// quietly diverge.
/// </para>
/// </remarks>
public sealed record ModuleManifest
{
    /// <summary>Short module name, e.g. <c>invoice</c>.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The ONE domain this module owns, e.g. <c>invoice.generation</c>. Two
    /// modules claiming the same domain fails the boot.
    /// </summary>
    public required string Solves { get; init; }

    /// <summary>Semantic version of the module.</summary>
    public string Version { get; init; } = "0.0.0";

    /// <summary>Module domains this one depends on. Every entry must be some registered module's <see cref="Solves"/>.</summary>
    public IReadOnlyList<string> Requires { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Contract type names this module publishes to others. Informational for the
    /// kernel; the enforcement is that everything else is bound internally.
    /// </summary>
    public IReadOnlyList<string> Exposes { get; init; } = Array.Empty<string>();

    /// <summary>Integration event names this module emits. Informational, for tooling.</summary>
    public IReadOnlyList<string> Emits { get; init; } = Array.Empty<string>();

    /// <summary>
    /// The port interfaces this module needs bound, e.g.
    /// <c>["IDatabasePort", "ICachePort"]</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// NOT IN THE PHP KERNEL, and added for the same reason <c>config[]</c> exists
    /// there. A port is resolved from the application-lifetime container, so it is
    /// deliberately absent from <c>requires[]</c> — which leaves nothing anywhere
    /// declaring that a module cannot work without a database. The failure
    /// therefore arrives at the first dispatch that reaches the repository, as an
    /// unbound-contract error naming the container.
    /// </para>
    /// <para>
    /// Declaring them makes it a startup failure naming the module and the port,
    /// which is the same trade <c>config[]</c> makes for settings: say what you
    /// need, and find out at launch instead of in the field.
    /// </para>
    /// <para>
    /// Optional ports are deliberately NOT declared here. A module that takes
    /// <c>ICachePort? cache = null</c> and degrades gracefully is saying the port
    /// is optional; listing it would turn a graceful degradation into a refusal
    /// to start.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string> Ports { get; init; } = Array.Empty<string>();

    /// <summary>Prepended to every action name this module declares.</summary>
    public string ActionPrefix { get; init; } = string.Empty;

    /// <summary>Merged in front of every action's own filters.</summary>
    public IReadOnlyList<string> ActionFilters { get; init; } = Array.Empty<string>();

    /// <summary>Unioned with every action's own requires.</summary>
    public IReadOnlyList<string> ActionRequires { get; init; } = Array.Empty<string>();

    /// <summary>Actions declared at the top level.</summary>
    public IReadOnlyList<ActionDeclaration> Actions { get; init; } = Array.Empty<ActionDeclaration>();

    /// <summary>Action groups, expanded into flat actions at boot.</summary>
    public IReadOnlyList<ActionGroupDeclaration> Groups { get; init; } = Array.Empty<ActionGroupDeclaration>();

    /// <summary>Every setting this module reads. An undeclared setting fails the boot.</summary>
    public IReadOnlyList<ConfigDeclaration> Config { get; init; } = Array.Empty<ConfigDeclaration>();

    /// <summary>
    /// Where this manifest was read from, for error messages. An embedded
    /// resource name, or a file path.
    /// </summary>
    public string Source { get; init; } = string.Empty;
}
