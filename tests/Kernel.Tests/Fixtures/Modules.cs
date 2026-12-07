using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;
using AlfacodeTeam.ServicePlatform.Contracts;
using AlfacodeTeam.ServicePlatform.Manifest;

namespace KernelTests.Fixtures;

// Each fixture module names its module.json explicitly. The manifest files live in
// Fixtures/ and are embedded under the LogicalName the attribute gives.

[ModuleManifestResource("Fixtures.greeting.module.json")]
public sealed class GreetingModule : ModuleBase
{
    public override string Solves => "greeting.core";

    public override IReadOnlyList<Type> Exposes => new[] { typeof(IGreetingService) };

    public override void Register(ModuleContainer container)
    {
        container.BindInternal<IGreetingRepository>(_ => new GreetingRepository());
        container.Bind<IGreetingService>(resolver => new GreetingService(resolver.Make<IGreetingRepository>()));
    }
}

/// <summary>Claims the same domain as <see cref="GreetingModule"/>. The boot must refuse both.</summary>
[ModuleManifestResource("Fixtures.greeting-duplicate.module.json")]
public sealed class GreetingDuplicateModule : ModuleBase
{
    public override string Solves => "greeting.core";

    public override void Register(ModuleContainer container)
    {
    }
}

/// <summary>Declares a dependency in code that its module.json does not.</summary>
[ModuleManifestResource("Fixtures.drift.module.json")]
public sealed class DriftModule : ModuleBase
{
    public override string Solves => "drift.core";

    public override IReadOnlyList<string> Requires => new[] { "greeting.core" };

    public override void Register(ModuleContainer container)
    {
    }
}

/// <summary>Declares two settings: one required with no default, one with a default.</summary>
[ModuleManifestResource("Fixtures.config.module.json")]
public sealed class ConfigModule : ModuleBase
{
    public override string Solves => "config.core";

    public override void Register(ModuleContainer container)
    {
    }
}

/// <summary>Requires a domain nothing solves. Code and manifest agree, so only the graph check catches it.</summary>
[ModuleManifestResource("Fixtures.orphan.module.json")]
public sealed class OrphanModule : ModuleBase
{
    public override string Solves => "orphan.core";

    public override IReadOnlyList<string> Requires => new[] { "nothing.solves.this" };

    public override void Register(ModuleContainer container)
    {
    }
}

[ModuleManifestResource("Fixtures.broken-handler.module.json")]
public sealed class BrokenHandlerModule : ModuleBase
{
    public override string Solves => "broken.core";

    public override void Register(ModuleContainer container)
    {
    }
}

[ModuleManifestResource("Fixtures.bad-return.module.json")]
public sealed class BadReturnModule : ModuleBase
{
    public override string Solves => "badreturn.core";

    public override void Register(ModuleContainer container)
    {
    }
}

[ModuleManifestResource("Fixtures.fault.module.json")]
public sealed class FaultModule : ModuleBase
{
    public override string Solves => "fault.core";

    public override void Register(ModuleContainer container)
    {
    }
}

/// <summary>
/// Registers the hooks and filter aliases the pipeline tests use. Its manifest has
/// no actions: the tests attach the pipeline's actions as application actions.
/// </summary>
[ModuleManifestResource("Fixtures.pipeline.module.json")]
public sealed class PipelineModule : ModuleBase
{
    public override string Solves => "pipeline.core";

    public override void Register(ModuleContainer container)
    {
    }

    public override void Boot(IKernelBootContext context)
    {
        // Registered out of priority order on purpose: the kernel must sort them.
        context.Actions.Hook<HookThird>(ActionHookSlot.AfterSecurity, priority: 60);
        context.Actions.Hook<HookFirst>(ActionHookSlot.AfterSecurity, priority: 10);
        context.Actions.Hook<HookSecond>(ActionHookSlot.AfterSecurity, priority: 30);
        context.Actions.Hook<ResultObserver>(ActionHookSlot.AfterExecute, priority: 50);

        context.Actions.Filter<OuterFilter>("trace.outer");
        context.Actions.Filter<InnerFilter>("trace.inner");
        context.Actions.Filter<TwiceFilter>("twice");
    }
}
