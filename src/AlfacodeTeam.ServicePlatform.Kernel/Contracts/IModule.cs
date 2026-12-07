using System;
using System.Collections.Generic;
using AlfacodeTeam.ServicePlatform.Config;
using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Events;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;

namespace AlfacodeTeam.ServicePlatform.Contracts;

/// <summary>
/// What the kernel hands a module during <see cref="IModule.Boot"/>.
/// </summary>
/// <remarks>
/// <para>
/// ONE PARAMETER, NOT FOUR. The PHP contract is
/// <c>boot(HttpPipeline, CliPipeline, WorkerPipeline, EventBus)</c> — every
/// surface the kernel has, passed positionally to every module whether it wants
/// them or not. That signature cannot grow: adding a fifth surface is a breaking
/// change to every module in every plugin repository, which is a strong incentive
/// never to add one.
/// </para>
/// <para>
/// A context object makes the CLI and worker surfaces additive when they land in
/// a later phase, and lets a module take only what it uses.
/// </para>
/// </remarks>
public interface IKernelBootContext
{
    /// <summary>
    /// The action pipeline. Register hooks and publish filter aliases here.
    /// </summary>
    ActionPipeline Actions { get; }

    /// <summary>The event bus. Register subscriptions here.</summary>
    EventBus Events { get; }

    /// <summary>
    /// The compiled configuration.
    /// </summary>
    /// <remarks>
    /// Available DURING boot, so a module can decide what to wire from
    /// configuration — register a hook only when a feature is enabled, pick one of
    /// two filters. The PHP kernel binds its config repository before module boot
    /// for the same reason.
    /// </remarks>
    ConfigRepository Config { get; }

    /// <summary>
    /// Read-only access to the application-lifetime ports.
    /// </summary>
    /// <remarks>
    /// An <see cref="IResolver"/>, not the container, so a module cannot register
    /// into the application-lifetime container from <c>Boot()</c>. Per-action
    /// bindings belong in <see cref="IModule.Register"/>; this is for READING a
    /// port in order to decide what to wire.
    /// </remarks>
    IResolver Ports { get; }
}

/// <summary>
/// Every module implements this. The kernel's one seam to a business domain.
/// </summary>
/// <remarks>
/// <para>
/// A module owns exactly ONE domain, declares what it needs, publishes what others
/// may use, and keeps everything else to itself. The kernel knows nothing about
/// what any of them do.
/// </para>
/// <para>
/// <see cref="Solves"/>, <see cref="Requires"/> and <see cref="Exposes"/> MIRROR
/// <c>module.json</c>, which is the single source of truth the kernel actually
/// reads. They exist here so a reader of the code sees the same facts as a reader
/// of the manifest — and because a C# property can name a <see cref="Type"/>,
/// which a JSON string cannot, so a renamed contract is a build error on this side.
/// </para>
/// <para>
/// THE TWO ARE CHECKED AGAINST EACH OTHER AT BOOT. The PHP contract says these
/// methods "must stay in sync" with the manifest and nothing verifies it, so
/// drift is silent and the manifest quietly wins. <c>DetectManifestDriftStage</c>
/// fails the boot instead, naming both values — because the failure mode of
/// silent drift is a module that declares a dependency in code, does not get it,
/// and reports an unbound contract from somewhere else entirely.
/// </para>
/// </remarks>
public interface IModule
{
    /// <summary>
    /// The single domain this module owns, e.g. <c>invoice.generation</c>. Must
    /// equal <c>module.json</c> <c>"solves"</c>.
    /// </summary>
    string Solves { get; }

    /// <summary>
    /// The module DOMAINS this one depends on — other modules' <see cref="Solves"/>
    /// values. Must equal <c>module.json</c> <c>"requires"</c>.
    /// </summary>
    /// <remarks>
    /// PORTS ARE NOT LISTED HERE. A port is resolved from the application-lifetime
    /// container and is available to every module; listing one would imply the
    /// kernel should load something for it, and there is nothing to load.
    /// </remarks>
    IReadOnlyList<string> Requires { get; }

    /// <summary>
    /// The contract types other modules may resolve. Must match
    /// <c>module.json</c> <c>"exposes"</c>.
    /// </summary>
    /// <remarks>
    /// Declaring a type here does not publish it; binding it with
    /// <c>container.Bind</c> rather than <c>container.BindInternal</c> does. This
    /// is the statement of intent the boot compiler checks that binding against.
    /// </remarks>
    IReadOnlyList<Type> Exposes { get; }

    /// <summary>
    /// Register this module's DI bindings. Called once per action, when this
    /// module is in that action's dependency graph.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>container.Bind</c> for a published contract;
    /// <c>container.BindInternal</c> for everything else. The default should be
    /// internal: a binding is published because something outside needs it, not
    /// because publishing was the shorter call.
    /// </para>
    /// <para>
    /// This runs on EVERY action that needs the module, so it must be cheap and
    /// must not do I/O. Register factories, not results.
    /// </para>
    /// </remarks>
    void Register(ModuleContainer container);

    /// <summary>
    /// Register pipeline hooks, filter aliases and event subscriptions. Called
    /// ONCE, when the kernel materializes.
    /// </summary>
    /// <remarks>
    /// Once, not per action — so the routing tables are fixed before the first
    /// action runs and never change under one. A module with nothing to wire leaves
    /// this empty.
    /// </remarks>
    void Boot(IKernelBootContext context);
}

/// <summary>
/// A convenience base for a module with nothing to wire in <see cref="IModule.Boot"/>.
/// </summary>
/// <remarks>
/// Most modules only bind services, and an empty <c>Boot</c> in every one of them
/// is noise that makes the modules which DO wire something harder to spot.
/// </remarks>
public abstract class ModuleBase : IModule
{
    /// <inheritdoc />
    public abstract string Solves { get; }

    /// <inheritdoc />
    public virtual IReadOnlyList<string> Requires => Array.Empty<string>();

    /// <inheritdoc />
    public virtual IReadOnlyList<Type> Exposes => Array.Empty<Type>();

    /// <inheritdoc />
    public abstract void Register(ModuleContainer container);

    /// <inheritdoc />
    public virtual void Boot(IKernelBootContext context)
    {
    }
}
