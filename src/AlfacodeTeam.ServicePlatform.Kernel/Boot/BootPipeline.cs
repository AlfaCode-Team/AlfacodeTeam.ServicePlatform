using System;
using System.Collections.Generic;
using AlfacodeTeam.ServicePlatform.Boot.Stages;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Manifest;

namespace AlfacodeTeam.ServicePlatform.Boot;

/// <summary>
/// Runs every startup check and compilation, in a fixed order, failing fast.
/// </summary>
/// <remarks>
/// <para>
/// THE APPLICATION NEVER STARTS WITH A KNOWN-BAD CONFIGURATION. Missing settings,
/// two modules claiming one domain, a module whose code and manifest disagree, a
/// dependency cycle, an unknown <c>requires[]</c> entry, a handler that does not
/// exist, a filter nobody registered, an unbound port a module declared — every
/// one of these is caught here, at launch, with a message naming what to change.
/// </para>
/// <para>
/// This matters more for installed desktop software than for a server. A server's
/// bad deploy is noticed in minutes by the person who deployed it, and rolled
/// back. A desktop application's bad build is noticed by a user, a week later,
/// on a machine nobody can attach a debugger to — and what they report is "it
/// doesn't work".
/// </para>
/// <para>
/// ORDER IS LOAD-BEARING. Each stage depends on what the previous ones
/// established:
/// </para>
/// <list type="number">
/// <item><description>
/// <b>validate-config</b> — first, because a module cannot be meaningfully
/// checked while the settings it reads are missing.
/// </description></item>
/// <item><description>
/// <b>detect-conflicts</b> — before any graph is built, because a domain is the
/// key the graph and every container scope use.
/// </description></item>
/// <item><description>
/// <b>detect-manifest-drift</b> — before the graph is built from the manifest, so
/// a graph that disagrees with the code is never built at all.
/// </description></item>
/// <item><description>
/// <b>compile-service-graph</b> — validates <c>requires[]</c> and refuses cycles.
/// </description></item>
/// <item><description>
/// <b>compile-actions</b> — needs the graph, to validate each action's own
/// <c>requires[]</c>.
/// </description></item>
/// <item><description>
/// <b>register-ports</b> — needs the manifests, to know which ports were declared.
/// </description></item>
/// <item><description>
/// <b>bind-security</b> — last, and hands the port-aware layers the container
/// once everything else has agreed the configuration is sound.
/// </description></item>
/// </list>
/// <para>
/// NO BOOT CACHE, AND NONE IS NEEDED. The PHP kernel has an opt-in
/// <c>BOOT_CACHE</c>, a stamp file, and invalidation rules, because under PHP-FPM
/// every request re-executes the bootstrap and recompiles manifests byte-identical
/// to the previous request's — ~2ms and ~150KB of writes per request. A desktop
/// application runs this ONCE, at launch, and holds the result in memory for the
/// life of the process. The entire mechanism, and the stale-cache failure mode
/// that comes with it, simply does not apply.
/// </para>
/// </remarks>
public sealed class BootPipeline
{
    private readonly IBootStage[] _stages;

    public BootPipeline(IEnumerable<IBootStage>? stages = null)
    {
        _stages = stages is null
            ? DefaultStages()
            : System.Linq.Enumerable.ToArray(stages);
    }

    /// <summary>The stages this pipeline will run, in order.</summary>
    public IReadOnlyList<IBootStage> Stages => _stages;

    /// <summary>The kernel's standard stages.</summary>
    public static IBootStage[] DefaultStages() =>
    [
        new ValidateConfigStage(),
        new DetectConflictsStage(),
        new DetectManifestDriftStage(),
        new CompileServiceManifestStage(),
        new CompileActionManifestStage(),
        new RegisterPortsStage(),
        new BindSecurityStage(),
    ];

    /// <summary>
    /// Run every stage and return the compiled result.
    /// </summary>
    /// <exception cref="BootFailureException">
    /// Any stage failed. The message names the stage and carries the stage's own
    /// explanation.
    /// </exception>
    public CompiledManifests Run(BootContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        foreach (var stage in _stages)
        {
            try
            {
                stage.Run(context);
            }
            catch (BootException e)
            {
                throw new BootFailureException(
                    $"Startup failed at [{stage.Name}].\n\n{e.Message}",
                    stage: stage.Name,
                    innerException: e);
            }
            catch (BootFailureException)
            {
                // Already attributed to a stage — let it through rather than
                // nesting one failure message inside another.
                throw;
            }
            catch (Exception e)
            {
                // A stage threw something it did not mean to. Still a startup
                // failure, but the message says it was unexpected so the reader
                // knows to look at the stage rather than at their configuration.
                throw new BootFailureException(
                    $"Startup failed at [{stage.Name}] with an unexpected "
                    + $"{e.GetType().Name}: {e.Message}\n"
                    + "This is a fault in the boot stage itself rather than in the application's "
                    + "configuration.",
                    stage: stage.Name,
                    innerException: e);
            }
        }

        return context.ToManifests();
    }
}
