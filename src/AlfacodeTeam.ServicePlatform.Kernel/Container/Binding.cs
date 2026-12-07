using System;

namespace AlfacodeTeam.ServicePlatform.Container;

/// <summary>
/// One registration: how to build a type, and whether the result is reused.
/// </summary>
/// <param name="Factory">
/// Builds the instance. Receives a scope-aware <see cref="IResolver"/> so its own
/// <c>Make</c> calls inherit the owning module's scope and the cycle-detection
/// chain.
/// </param>
/// <param name="Shared">
/// <c>true</c> to build once and reuse. In a <see cref="CoreContainer"/> that
/// means for the life of the process; in a <see cref="ModuleContainer"/> it means
/// for the life of ONE action — the distinction the whole container split exists
/// to make.
/// </param>
/// <remarks>
/// FACTORIES ARE SYNCHRONOUS, DELIBERATELY. There is no
/// <c>Func&lt;IResolver, Task&lt;object&gt;&gt;</c> overload and resolution never
/// awaits. If constructing a service could do I/O, then resolving a dependency
/// becomes something that can block a UI thread, time out, or fail halfway
/// through an object graph — and every <c>Make()</c> call site inherits that.
/// A port adapter that needs a connection opens it lazily inside the port method,
/// which is already async. Building the graph stays cheap; doing the work stays
/// cancellable.
/// </remarks>
internal sealed record Binding(Func<IResolver, object> Factory, bool Shared);
