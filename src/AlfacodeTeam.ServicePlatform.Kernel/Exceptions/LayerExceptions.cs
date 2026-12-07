using System;
using System.Collections.Generic;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;

namespace AlfacodeTeam.ServicePlatform.Exceptions;

// One exception per ARCHITECTURAL LAYER, grouped in one file because each is a
// handful of lines and they are only ever read as a set — the thing a reader
// wants is the comparison between them, which a single file shows and thirteen
// files hide.
//
// The mapping below IS the contract. It is the reason a service can throw
// without knowing what a window looks like, and a window can render a failure
// without knowing which layer produced it:
//
//   LAYER        EXCEPTION               STATUS            SEVERITY
//   domain       DomainException         Invalid           Info
//   service      ServiceException        Invalid | Failed  Warning
//   repository   RepositoryException     Failed            Critical
//   gateway      GatewayException        Unavailable       Critical
//   security     SecurityException       Unauthenticated   Warning
//                                        | Forbidden
//   kernel       KernelException         Failed            Critical
//   validation   ValidationException     Invalid           Info
//   concurrency  OptimisticLockException Conflict          Info
//   locking      LockTimeoutException    Throttled         Warning

/// <summary>
/// A domain rule was broken. Thrown from the Domain layer, which imports nothing.
/// </summary>
/// <remarks>
/// The PHP kernel tells the Domain layer to throw PHP's built-in
/// <c>\DomainException</c>, because a domain entity may import nothing — not even
/// a framework exception. .NET has no built-in equivalent, so this type exists;
/// it deliberately adds no constructor parameter beyond the message, so a
/// <c>Domain/</c> type still needs no knowledge of layers or context bags to use it.
/// </remarks>
public sealed class DomainException : FrameworkException
{
    public DomainException(string message, Exception? innerException = null)
        : base(message, layer: "domain", context: null, innerException: innerException)
    {
    }

    public override ActionStatus Status => ActionStatus.Invalid;

    public override ErrorSeverity Severity => ErrorSeverity.Info;

    public override string Code => "domain.rule_violated";
}

/// <summary>
/// An application service refused or failed. The default layer exception for
/// business operations.
/// </summary>
public sealed class ServiceException : FrameworkException
{
    private readonly ActionStatus _status;
    private readonly string _code;

    /// <param name="code">
    /// The stable machine code, conventionally <c>module.action.verb</c> —
    /// <c>invoice.create.failed</c>, <c>invoice.creation.unauthorized</c>. It is
    /// the first parameter because it is the part a caller branches on, and the
    /// PHP kernel passes it first for the same reason.
    /// </param>
    public ServiceException(
        string code,
        string message,
        string layer = "service",
        ActionStatus status = ActionStatus.Invalid,
        IReadOnlyDictionary<string, object?>? context = null,
        Exception? innerException = null)
        : base(message, layer, context, innerException)
    {
        _code = code;
        _status = status;
    }

    public override ActionStatus Status => _status;

    public override ErrorSeverity Severity => ErrorSeverity.Warning;

    public override string Code => _code;
}

/// <summary>
/// Persistence failed. ALWAYS translated from the driver's own exception — a
/// vendor exception must never escape the repository layer.
/// </summary>
public sealed class RepositoryException : FrameworkException
{
    public RepositoryException(
        string message,
        string layer = "repository",
        IReadOnlyDictionary<string, object?>? context = null,
        Exception? innerException = null)
        : base(message, layer, context, innerException)
    {
    }

    public override ActionStatus Status => ActionStatus.Failed;

    public override ErrorSeverity Severity => ErrorSeverity.Critical;

    public override string Code => "repository.failed";

    /// <summary>
    /// A fixed sentence, NOT <see cref="Exception.Message"/>.
    /// </summary>
    /// <remarks>
    /// Repository messages quote the driver's, and a driver error routinely
    /// names the table, the column, the constraint or the host. On the desktop
    /// that text lands in a dialog box on the user's screen, which is a worse
    /// place for a schema dump than a server log — and in a support screenshot,
    /// a more durable one. The real message still reaches the notifiers.
    /// </remarks>
    public override string PublicMessage => "Could not read or save your data. Please try again.";
}

/// <summary>
/// An external vendor failed. ALWAYS translated from the SDK's own exception.
/// </summary>
public sealed class GatewayException : FrameworkException
{
    public GatewayException(
        string message,
        string layer = "gateway",
        IReadOnlyDictionary<string, object?>? context = null,
        Exception? innerException = null)
        : base(message, layer, context, innerException)
    {
    }

    public override ActionStatus Status => ActionStatus.Unavailable;

    public override ErrorSeverity Severity => ErrorSeverity.Critical;

    public override string Code => "gateway.failed";

    /// <summary>A fixed sentence — see <see cref="RepositoryException.PublicMessage"/>.</summary>
    public override string PublicMessage => "A service this needs is not responding. Please try again shortly.";
}

/// <summary>
/// Authentication or authorization refused the operation.
/// </summary>
/// <remarks>
/// NOT for the security gateway. A gateway layer returns
/// <c>SecurityVerdict.Deny(...)</c> and never throws — see
/// <c>ISecurityLayer</c>. This exception is for an authorization check inside a
/// SERVICE, which is where the PHP kernel puts authorization.
/// </remarks>
public sealed class SecurityException : FrameworkException
{
    private readonly ActionStatus _status;

    public SecurityException(
        string message,
        string layer = "security",
        bool authenticated = true,
        IReadOnlyDictionary<string, object?>? context = null,
        Exception? innerException = null)
        : base(message, layer, context, innerException)
    {
        // Authenticated-but-refused and not-authenticated-at-all are different
        // outcomes for a UI: one shows "you cannot do that", the other routes to
        // sign-in. Collapsing them sends a signed-in user to the login screen,
        // where signing in again changes nothing.
        _status = authenticated ? ActionStatus.Forbidden : ActionStatus.Unauthenticated;
    }

    public override ActionStatus Status => _status;

    public override ErrorSeverity Severity => ErrorSeverity.Warning;

    public override string Code =>
        _status == ActionStatus.Forbidden ? "security.forbidden" : "security.unauthenticated";
}

/// <summary>The kernel itself failed: a missing manifest entry, an unloadable module.</summary>
public sealed class KernelException : FrameworkException
{
    public KernelException(
        string message,
        string layer = "kernel",
        IReadOnlyDictionary<string, object?>? context = null,
        Exception? innerException = null)
        : base(message, layer, context, innerException)
    {
    }

    public override ActionStatus Status => ActionStatus.Failed;

    public override ErrorSeverity Severity => ErrorSeverity.Critical;

    public override string Code => "kernel.failed";
}

/// <summary>
/// Input failed validation, with field-level messages a form binds directly.
/// </summary>
public sealed class ValidationException : FrameworkException
{
    public ValidationException(
        IReadOnlyDictionary<string, string> errors,
        string message = "Validation failed.")
        : base(message, layer: "validation")
    {
        ArgumentNullException.ThrowIfNull(errors);
        Errors = errors;
    }

    /// <summary>Field name to message. Flows into <see cref="ActionError.Fields"/>.</summary>
    public IReadOnlyDictionary<string, string> Errors { get; }

    public override ActionStatus Status => ActionStatus.Invalid;

    public override ErrorSeverity Severity => ErrorSeverity.Info;

    public override string Code => "validation.failed";

    /// <summary>Validate one field — the common case, spelled short.</summary>
    public static ValidationException ForField(string field, string message) =>
        new(new Dictionary<string, string>(1) { [field] = message });
}

/// <summary>
/// A row changed under us. The caller should re-read and retry, or tell the user
/// someone else got there first.
/// </summary>
public sealed class OptimisticLockException : FrameworkException
{
    public OptimisticLockException(
        string message = "This record was changed by someone else while you were editing it.",
        IReadOnlyDictionary<string, object?>? context = null,
        Exception? innerException = null)
        : base(message, layer: "repository.concurrency", context: context, innerException: innerException)
    {
    }

    public override ActionStatus Status => ActionStatus.Conflict;

    public override ErrorSeverity Severity => ErrorSeverity.Info;

    public override string Code => "concurrency.stale_write";
}

/// <summary>A mutual-exclusion lock could not be acquired in time.</summary>
public sealed class LockTimeoutException : FrameworkException
{
    public LockTimeoutException(
        string lockKey,
        TimeSpan waited,
        Exception? innerException = null)
        : base(
            $"Could not acquire lock [{lockKey}] after {waited.TotalSeconds:0.###}s.",
            layer: "lock",
            context: new Dictionary<string, object?>(2)
            {
                ["key"] = lockKey,
                ["waited_seconds"] = waited.TotalSeconds,
            },
            innerException: innerException)
    {
        LockKey = lockKey;
        Waited = waited;
    }

    /// <summary>The key that was contended.</summary>
    public string LockKey { get; }

    /// <summary>How long acquisition was attempted before giving up.</summary>
    public TimeSpan Waited { get; }

    public override ActionStatus Status => ActionStatus.Throttled;

    public override ErrorSeverity Severity => ErrorSeverity.Warning;

    public override string Code => "lock.timeout";

    public override string PublicMessage => "That is already in progress. Please wait a moment and try again.";
}
