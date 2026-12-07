using System;
using System.Collections.Generic;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;

namespace AlfacodeTeam.ServicePlatform.Exceptions;

// Exceptions raised BEFORE the application is serving anything: during the boot
// pipeline, or by the containers enforcing scope isolation.
//
// Every one of these is a DEVELOPER-FACING failure, and the messages are written
// accordingly — long, specific, and ending in what to change. None of them is
// ever shown to a user, because an application that raises one does not start.

/// <summary>
/// A single boot stage found a problem. Caught by the boot pipeline and
/// re-thrown as a <see cref="BootFailureException"/> naming the stage.
/// </summary>
public sealed class BootException : FrameworkException
{
    public BootException(
        string message,
        IReadOnlyDictionary<string, object?>? context = null,
        Exception? innerException = null)
        : base(message, layer: "boot", context: context, innerException: innerException)
    {
    }

    public override ActionStatus Status => ActionStatus.Failed;

    public override ErrorSeverity Severity => ErrorSeverity.Critical;

    public override string Code => "boot.invalid";
}

/// <summary>
/// The boot pipeline failed. The application does not start.
/// </summary>
/// <remarks>
/// FAIL FAST, AND LOUDLY. Every invariant the boot pipeline checks — declared
/// config present, no two modules solving the same domain, no dependency cycle,
/// every <c>requires[]</c> entry known, every port bound — is one that would
/// otherwise surface much later as an unbound dependency deep inside an
/// unrelated feature, on a machine you cannot attach a debugger to. A desktop
/// application makes that worse than a server does: the stack trace is on
/// someone else's computer.
/// </remarks>
public sealed class BootFailureException : FrameworkException
{
    public BootFailureException(
        string message,
        string? stage = null,
        Exception? innerException = null)
        : base(
            message,
            layer: "boot",
            context: stage is null ? null : new Dictionary<string, object?>(1) { ["stage"] = stage },
            innerException: innerException)
    {
        Stage = stage;
    }

    /// <summary>The boot stage that failed, when one can be named.</summary>
    public string? Stage { get; }

    public override ActionStatus Status => ActionStatus.Failed;

    public override ErrorSeverity Severity => ErrorSeverity.Critical;

    public override string Code => "boot.failed";
}

/// <summary>
/// A module's internal binding was resolved from another module's scope. The
/// runtime enforcement behind the Five Access Rules.
/// </summary>
/// <remarks>
/// This is the exception that makes module isolation real rather than
/// documented. <c>ModuleContainer.BindInternal</c> records the scope that
/// registered a binding; resolving it from any other scope throws this. A module
/// that wants another module's work asks for its PUBLISHED contract, which is
/// the whole point of publishing one.
/// </remarks>
public sealed class ScopeViolationException : FrameworkException
{
    public ScopeViolationException(string message)
        : base(message, layer: "container.scope")
    {
    }

    public override ActionStatus Status => ActionStatus.Failed;

    public override ErrorSeverity Severity => ErrorSeverity.Critical;

    public override string Code => "container.scope_violation";
}

/// <summary>
/// A module's <c>requires[]</c> chain forms a cycle. Detected at boot, with the
/// full path in the message.
/// </summary>
public sealed class CircularDependencyException : FrameworkException
{
    public CircularDependencyException(string message)
        : base(message, layer: "kernel.loading")
    {
    }

    public override ActionStatus Status => ActionStatus.Failed;

    public override ErrorSeverity Severity => ErrorSeverity.Critical;

    public override string Code => "kernel.circular_dependency";
}

/// <summary>
/// Nothing is bound for the requested type, and it could not be autowired.
/// </summary>
/// <remarks>
/// Kept distinct from a general container failure for the reason the PHP kernel
/// documents at length: "nothing bound" is the signal the container uses to
/// decide whether an OPTIONAL constructor parameter (<c>IThing? thing = null</c>)
/// should receive its default. Collapsing it into a generic resolution failure
/// turned every optional collaborator into a hard failure whenever the module
/// providing it was not in that action's dependency graph.
/// </remarks>
public sealed class EntryNotFoundException : FrameworkException
{
    public EntryNotFoundException(string message, Type? missingType = null, Exception? innerException = null)
        : base(
            message,
            layer: "container",
            context: missingType is null
                ? null
                : new Dictionary<string, object?>(1) { ["type"] = missingType.FullName },
            innerException: innerException)
    {
        MissingType = missingType;
    }

    /// <summary>
    /// The type that had no binding.
    /// </summary>
    /// <remarks>
    /// Load-bearing, not diagnostic. The container defaults an OPTIONAL
    /// constructor parameter when its own type is unbound — and must NOT default
    /// it when the parameter's type resolved fine but something deeper inside it
    /// was missing. Without the type on the exception, the only available test is
    /// "an EntryNotFoundException came out of this subtree", which silently turns
    /// a genuine wiring gap three levels down into a <c>null</c> collaborator and
    /// a feature that quietly does nothing.
    /// </remarks>
    public Type? MissingType { get; }

    public override ActionStatus Status => ActionStatus.Failed;

    public override ErrorSeverity Severity => ErrorSeverity.Critical;

    public override string Code => "container.not_found";
}

/// <summary>
/// A binding exists but could not be constructed — an unsatisfiable constructor,
/// a throwing factory, an unresolvable parameter type.
/// </summary>
/// <remarks>
/// Distinct from <see cref="EntryNotFoundException"/> on purpose. "I do not know
/// about this type" and "I know about it and building it failed" send a reader to
/// different places: the first to a <c>Register()</c> method, the second to a
/// constructor. The container carries the resolution chain in the message so the
/// second one names the whole path, not just the leaf that blew up.
/// </remarks>
public sealed class BindingResolutionException : FrameworkException
{
    public BindingResolutionException(string message, Exception? innerException = null)
        : base(message, layer: "container", context: null, innerException: innerException)
    {
    }

    public override ActionStatus Status => ActionStatus.Failed;

    public override ErrorSeverity Severity => ErrorSeverity.Critical;

    public override string Code => "container.resolution_failed";
}
