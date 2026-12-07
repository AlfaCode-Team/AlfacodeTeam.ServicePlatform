using System;
using System.Collections.Generic;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;

namespace AlfacodeTeam.ServicePlatform.Error;

/// <summary>
/// Turns an exception into the outcome a UI sees and the severity a notifier
/// routes on.
/// </summary>
/// <remarks>
/// <para>
/// FIRST-PARTY EXCEPTIONS CLASSIFY THEMSELVES. Anything implementing
/// <see cref="IStatusAware"/> is asked, rather than matched against a list here.
/// That is what lets a module add an exception type the kernel has never heard of
/// and have it reported correctly — where a <c>switch</c> in this file would
/// fall through to "internal error" and give no sign it had.
/// </para>
/// <para>
/// THE REST IS A SHORT, DELIBERATE LIST. Only exceptions whose meaning is
/// unambiguous are mapped; everything else becomes
/// <see cref="ActionStatus.Failed"/> at <see cref="ErrorSeverity.Critical"/>. An
/// unrecognised exception is by definition one nobody has reasoned about, and the
/// safe reading of that is "this is broken", not "this is a validation problem".
/// </para>
/// <para>
/// THE PUBLIC MESSAGE IS NEVER <c>Exception.Message</c> FOR AN UNKNOWN EXCEPTION.
/// A third-party message can contain a connection string, a file path, a column
/// name or a chunk of SQL, and on the desktop it lands in a dialog on the user's
/// screen and then in a support screenshot. The real message goes to the
/// notifiers.
/// </para>
/// </remarks>
public static class ErrorClassifier
{
    /// <summary>How a failure should be reported.</summary>
    public readonly record struct Classification(
        ActionStatus Status,
        ErrorSeverity Severity,
        string Code,
        string PublicMessage,
        string Layer);

    /// <summary>Classify an exception.</summary>
    public static Classification Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        // 1. First-party exceptions know their own answer.
        if (exception is IStatusAware aware)
        {
            return new Classification(
                aware.Status,
                aware.Severity,
                aware.Code,
                aware.PublicMessage,
                exception is FrameworkException framework ? framework.Layer : string.Empty);
        }

        // 2. A small set of BCL exceptions whose meaning is not in doubt.
        return exception switch
        {
            OperationCanceledException => new Classification(
                ActionStatus.Cancelled,
                ErrorSeverity.Info,
                "cancelled",
                "The operation was cancelled.",
                string.Empty),

            // The user picked a file that has since moved, or a configured folder
            // is gone. Their problem to fix, and the path is safe to show: they
            // chose it.
            System.IO.FileNotFoundException notFound => new Classification(
                ActionStatus.NotFound,
                ErrorSeverity.Warning,
                "file.not_found",
                $"The file could not be found: {notFound.FileName}",
                "storage"),

            System.IO.DirectoryNotFoundException => new Classification(
                ActionStatus.NotFound,
                ErrorSeverity.Warning,
                "directory.not_found",
                "The folder could not be found.",
                "storage"),

            // Genuinely common on the desktop and genuinely actionable by the
            // user — the file is open in Excel, or the folder needs elevation.
            UnauthorizedAccessException => new Classification(
                ActionStatus.Forbidden,
                ErrorSeverity.Warning,
                "file.access_denied",
                "Windows would not allow access to that file or folder. It may be open in another "
                + "program, or require administrator permission.",
                "storage"),

            System.IO.IOException => new Classification(
                ActionStatus.Failed,
                ErrorSeverity.Warning,
                "io.failed",
                "A file could not be read or written. It may be in use by another program.",
                "storage"),

            TimeoutException => new Classification(
                ActionStatus.Unavailable,
                ErrorSeverity.Warning,
                "timeout",
                "That took too long and was stopped. Please try again.",
                string.Empty),

            // A bug in the calling code, not a user error. Critical, and the
            // message says nothing about which argument.
            ArgumentException or InvalidOperationException or NotSupportedException => new Classification(
                ActionStatus.Failed,
                ErrorSeverity.Critical,
                "internal_error",
                "Something went wrong. The details have been recorded.",
                string.Empty),

            _ => new Classification(
                ActionStatus.Failed,
                ErrorSeverity.Critical,
                "internal_error",
                "Something went wrong. The details have been recorded.",
                string.Empty),
        };
    }

    /// <summary>
    /// Build the result a caller receives, and the context the notifiers receive,
    /// from one exception.
    /// </summary>
    public static (ActionResult Result, ErrorContext Context) Describe(
        Exception exception,
        ActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(request);

        var classification = Classify(exception);

        var error = new ActionError
        {
            Code = classification.Code,
            Message = classification.PublicMessage,
            CorrelationId = request.CorrelationId,
            Layer = classification.Layer,
            // Field errors survive classification, because they ARE the message
            // for a validation failure: a form binds to them, and losing them
            // turns "the email is already taken" into "please correct the
            // highlighted fields" with nothing highlighted.
            Fields = exception is ValidationException validation
                ? validation.Errors
                : new Dictionary<string, string>(0),
        };

        var context = new ErrorContext
        {
            Exception = exception,
            ActionName = request.Name,
            CorrelationId = request.CorrelationId,
            Severity = classification.Severity,
            Code = classification.Code,
            Layer = classification.Layer,
            Identity = request.Identity,
            Diagnostics = exception is FrameworkException framework
                ? framework.Context
                : new Dictionary<string, object?>(0),
        };

        return (ActionResult.Failure(classification.Status, error), context);
    }
}
