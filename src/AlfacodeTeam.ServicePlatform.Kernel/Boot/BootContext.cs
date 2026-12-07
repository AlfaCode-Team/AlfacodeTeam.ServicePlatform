using System;
using System.Collections.Generic;
using AlfacodeTeam.ServicePlatform.Config;
using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Manifest;
using AlfacodeTeam.ServicePlatform.Security.Contracts;

namespace AlfacodeTeam.ServicePlatform.Boot;

/// <summary>
/// Everything the boot stages read, and everything they build. Passed from stage
/// to stage.
/// </summary>
/// <remarks>
/// <para>
/// MUTABLE, AND ONLY DURING BOOT. Stages write into the dictionaries below, and
/// the result is frozen into an immutable <see cref="CompiledManifests"/> at the
/// end. A context is used by one <c>Build()</c> on one thread and then discarded —
/// it is not the runtime's configuration, it is the compiler's scratch space.
/// </para>
/// <para>
/// Carrying the state here rather than returning it from each stage is what lets
/// a stage read what an earlier stage produced: the action compiler needs the
/// service graph to validate an action's <c>requires[]</c>, and the drift detector
/// needs the manifests the reader already parsed.
/// </para>
/// </remarks>
public sealed class BootContext
{
    public BootContext(
        IReadOnlyList<Type> moduleTypes,
        CoreContainer core,
        ManifestReader reader,
        ISettingsSource settings,
        IReadOnlyList<ISecurityLayer> securityLayers,
        IReadOnlyList<ApplicationAction> applicationActions,
        IReadOnlyList<string> disabledActions,
        IReadOnlyList<Type> essentialModules)
    {
        ModuleTypes = moduleTypes;
        Core = core;
        Reader = reader;
        Settings = settings;
        SecurityLayers = securityLayers;
        ApplicationActions = applicationActions;
        DisabledActions = disabledActions;
        EssentialModules = essentialModules;
    }

    // ── Inputs ───────────────────────────────────────────────────────────────

    /// <summary>The module provider types, in registration order.</summary>
    public IReadOnlyList<Type> ModuleTypes { get; }

    /// <summary>The application-lifetime container, for validating port bindings.</summary>
    public CoreContainer Core { get; }

    /// <summary>The shared manifest reader. Each <c>module.json</c> is parsed once.</summary>
    public ManifestReader Reader { get; }

    /// <summary>Where declared settings are read from.</summary>
    public ISettingsSource Settings { get; }

    /// <summary>The security layers, for validation.</summary>
    public IReadOnlyList<ISecurityLayer> SecurityLayers { get; }

    /// <summary>Actions the application declared itself. Compiled last, so they win.</summary>
    public IReadOnlyList<ApplicationAction> ApplicationActions { get; }

    /// <summary>
    /// Action names, or module domains, the application refuses to expose.
    /// </summary>
    /// <remarks>
    /// The third verb alongside "override" and "conflict", carried over from the
    /// PHP kernel's <c>routePolicy.disable</c>: a module OWNS its actions, but the
    /// application deploying it is the final authority on which of them exist. A
    /// spec matching nothing fails the boot, so a typo cannot silently leave an
    /// action exposed that somebody believed they had turned off.
    /// </remarks>
    public IReadOnlyList<string> DisabledActions { get; }

    /// <summary>Modules loaded into every action's container.</summary>
    public IReadOnlyList<Type> EssentialModules { get; }

    // ── Outputs, built by the stages ─────────────────────────────────────────

    /// <summary>The service graph, keyed by module domain.</summary>
    public Dictionary<string, ServiceEntry> Services { get; } = new(16, StringComparer.Ordinal);

    /// <summary>The compiled actions, keyed by name.</summary>
    public Dictionary<string, CompiledAction> Actions { get; } = new(64, StringComparer.Ordinal);

    /// <summary>The resolved settings, keyed by declared key.</summary>
    public Dictionary<string, string> Resolved { get; } = new(32, StringComparer.OrdinalIgnoreCase);

    /// <summary>Each module's parsed manifest, filled by the first stage that reads it.</summary>
    public Dictionary<Type, ModuleManifest> Manifests { get; } = new(16);

    /// <summary>Freeze the compiled result.</summary>
    public CompiledManifests ToManifests() => new(Services, Actions, Resolved);

    /// <summary>
    /// The manifest for a module, parsed once and cached in
    /// <see cref="Manifests"/>.
    /// </summary>
    public ModuleManifest ManifestFor(Type moduleType)
    {
        if (Manifests.TryGetValue(moduleType, out var cached))
        {
            return cached;
        }

        var manifest = Reader.Read(moduleType);
        Manifests[moduleType] = manifest;
        return manifest;
    }
}

/// <summary>One check or compilation step at startup.</summary>
/// <remarks>
/// <para>
/// A stage either passes or throws <see cref="Exceptions.BootException"/>. There is
/// no "warn and continue": every invariant checked at boot is one that would
/// otherwise surface much later, somewhere unrelated, on a machine nobody can
/// attach a debugger to.
/// </para>
/// <para>
/// A STAGE REPORTS EVERY PROBLEM IT FINDS, NOT THE FIRST. Three missing settings
/// should be three lines in one failure, not three consecutive build-run-fix
/// cycles.
/// </para>
/// </remarks>
public interface IBootStage
{
    /// <summary>A short name for the failure message.</summary>
    string Name { get; }

    /// <summary>Run the stage.</summary>
    void Run(BootContext context);
}
