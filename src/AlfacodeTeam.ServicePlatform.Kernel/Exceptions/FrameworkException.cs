using System;
using System.Collections.Generic;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;

namespace AlfacodeTeam.ServicePlatform.Exceptions;

/// <summary>How loudly a failure should be reported.</summary>
/// <remarks>
/// Severity is a property of the LAYER that failed, not of the message. A
/// rejected form field is <see cref="Info"/> however alarming its wording; a
/// repository that cannot reach its database is <see cref="Critical"/> however
/// calmly it says so. Declaring it on the exception type is what lets
/// <see cref="Error.ErrorPipeline"/> route without parsing anything.
/// </remarks>
public enum ErrorSeverity
{
    /// <summary>Expected, user-caused. Log it; do not wake anyone.</summary>
    Info = 0,

    /// <summary>Unexpected but contained. Worth a look.</summary>
    Warning = 1,

    /// <summary>The application or its infrastructure is broken. Notify.</summary>
    Critical = 2,
}

/// <summary>
/// An exception that knows which <see cref="ActionStatus"/> it becomes.
/// </summary>
/// <remarks>
/// This is the seam that keeps status mapping out of the pipeline. Without it,
/// <see cref="Pipelines.Actions.Stages.ErrorStage"/> would hold a <c>switch</c> over every
/// exception type in the application — a list that is wrong the moment a plugin
/// adds one, and wrong silently, by falling through to <c>Failed</c>. A plugin
/// implements this instead and its own exceptions map correctly without the
/// kernel knowing they exist.
/// </remarks>
public interface IStatusAware
{
    /// <summary>The outcome this failure should be reported as.</summary>
    ActionStatus Status { get; }

    /// <summary>How loudly to report it.</summary>
    ErrorSeverity Severity { get; }

    /// <summary>
    /// The stable machine code for the error envelope
    /// (<c>invoice.not_found</c>). UI code and tests branch on this.
    /// </summary>
    string Code { get; }

    /// <summary>
    /// The sentence a user may read. Must never contain a stack trace, SQL, a
    /// connection string or an exception type name — those reach the log through
    /// <see cref="FrameworkException.Context"/>, which is never shown.
    /// </summary>
    string PublicMessage { get; }
}

/// <summary>
/// Base class for every exception the kernel and its modules raise.
/// </summary>
/// <remarks>
/// <para>
/// Mirrors the PHP kernel's <c>FrameworkException</c>: a message, the
/// <see cref="Layer"/> that failed, and a typed <see cref="Context"/> bag for
/// the error log. The two extra members are <see cref="IStatusAware"/>'s, which
/// in PHP lived in a separate <c>HttpStatusAware</c> interface.
/// </para>
/// <para>
/// <see cref="Context"/> is for DIAGNOSIS and goes only to notifiers. Put the
/// ids and inputs that explain the failure in it. Do not put secrets in it: a
/// notifier may write it to a file or post it to a chat channel.
/// </para>
/// </remarks>
public abstract class FrameworkException : Exception, IStatusAware
{
    private static readonly IReadOnlyDictionary<string, object?> EmptyContext =
        new Dictionary<string, object?>(0);

    protected FrameworkException(
        string message,
        string layer = "",
        IReadOnlyDictionary<string, object?>? context = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Layer = layer ?? string.Empty;
        Context = context ?? EmptyContext;
    }

    /// <summary>
    /// Which layer failed: <c>service.invoice</c>, <c>repository.invoice</c>,
    /// <c>gateway.stripe.charge</c>. Diagnostic only.
    /// </summary>
    public string Layer { get; }

    /// <summary>Typed key/value diagnosis for the error log. Never shown to a user.</summary>
    public IReadOnlyDictionary<string, object?> Context { get; }

    /// <inheritdoc />
    public abstract ActionStatus Status { get; }

    /// <inheritdoc />
    public abstract ErrorSeverity Severity { get; }

    /// <inheritdoc />
    public virtual string Code => DefaultCode();

    /// <summary>
    /// By default the exception's own <see cref="Exception.Message"/> is treated
    /// as safe to show, because every kernel exception is raised by first-party
    /// code that wrote the message for this purpose.
    /// </summary>
    /// <remarks>
    /// <see cref="RepositoryException"/> and <see cref="GatewayException"/>
    /// deliberately override this to a fixed sentence: their messages routinely
    /// quote a vendor's, and a driver error can carry a table name, a column
    /// list or a host. That is the one place where "the message is first-party"
    /// stops being true.
    /// </remarks>
    public virtual string PublicMessage => Message;

    /// <summary>
    /// A code derived from the type name: <c>ServiceException</c> becomes
    /// <c>service_error</c>. Override <see cref="Code"/> to give a specific one.
    /// </summary>
    private string DefaultCode()
    {
        var name = GetType().Name;
        if (name.EndsWith("Exception", StringComparison.Ordinal))
        {
            name = name[..^"Exception".Length];
        }

        var builder = new System.Text.StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0)
                {
                    builder.Append('_');
                }

                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }

        builder.Append("_error");
        return builder.ToString();
    }
}
