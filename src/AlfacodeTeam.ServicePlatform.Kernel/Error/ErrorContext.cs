using System;
using System.Collections.Generic;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;
using AlfacodeTeam.ServicePlatform.Security;

namespace AlfacodeTeam.ServicePlatform.Error;

/// <summary>
/// Everything known about one failure, assembled once and handed to every
/// notifier.
/// </summary>
/// <remarks>
/// <para>
/// ASSEMBLED ONCE. Each notifier would otherwise re-derive the same facts from the
/// exception, and they would disagree — which is how a log line and an alert about
/// the same failure end up naming different causes.
/// </para>
/// <para>
/// THIS IS THE SIDE WHERE DETAIL BELONGS. It carries the exception, the stack, the
/// layer and the diagnostic bag; the <see cref="ActionError"/> the user sees
/// carries a sentence and a correlation id. The two are linked ONLY by
/// <see cref="CorrelationId"/>, which is exactly why that id has to appear in the
/// dialog: it is the one thing a user can read out that finds this record.
/// </para>
/// </remarks>
public sealed record ErrorContext
{
    /// <summary>The exception as thrown.</summary>
    public required Exception Exception { get; init; }

    /// <summary>The action that failed.</summary>
    public required string ActionName { get; init; }

    /// <summary>The id linking this record to what the user saw.</summary>
    public required string CorrelationId { get; init; }

    /// <summary>How loudly to report it.</summary>
    public required ErrorSeverity Severity { get; init; }

    /// <summary>The stable machine code.</summary>
    public required string Code { get; init; }

    /// <summary>The layer that raised it, when the exception named one.</summary>
    public string Layer { get; init; } = string.Empty;

    /// <summary>Who was doing it. <c>null</c> when the failure preceded identity resolution.</summary>
    public Identity? Identity { get; init; }

    /// <summary>Typed diagnosis from the exception. Never shown to a user.</summary>
    public IReadOnlyDictionary<string, object?> Diagnostics { get; init; } =
        new Dictionary<string, object?>(0);

    /// <summary>When it happened.</summary>
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>The machine it happened on. Useful once an application is installed anywhere.</summary>
    public string MachineName { get; init; } = Environment.MachineName;

    /// <summary>The full exception chain, outermost first, as readable text.</summary>
    public string DescribeChain()
    {
        var builder = new System.Text.StringBuilder(512);
        var current = Exception;
        var depth = 0;

        while (current is not null && depth < 10)
        {
            builder
                .Append(depth == 0 ? string.Empty : new string(' ', depth * 2) + "caused by: ")
                .Append(current.GetType().FullName)
                .Append(": ")
                .AppendLine(current.Message);

            current = current.InnerException;
            depth++;
        }

        return builder.ToString();
    }
}
