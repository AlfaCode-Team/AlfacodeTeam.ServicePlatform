using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Ports;

namespace AlfacodeTeam.ServicePlatform.Error.Notifiers;

/// <summary>
/// Reports a failure through the application's <see cref="ILoggerPort"/>.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS IS SEPARATE FROM <see cref="FileNotifier"/>. The file notifier is the
/// kernel's own guaranteed record and writes a fixed format to a fixed place. This
/// one goes wherever the APPLICATION sends its logs — the Windows event log, a
/// rolling structured log, a telemetry service — so a failure appears in the same
/// stream as everything else that happened before it, which is what makes it
/// possible to see what led up to it.
/// </para>
/// <para>
/// Both are normally installed. The duplication is the point: one is complete and
/// local, the other is contextual and wherever the operator looks.
/// </para>
/// </remarks>
public sealed class LoggerNotifier : IErrorNotifier
{
    private readonly ILoggerPort _logger;

    public LoggerNotifier(ILoggerPort logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "log";

    /// <inheritdoc />
    public Task NotifyAsync(ErrorContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var level = context.Severity switch
        {
            ErrorSeverity.Info => LogLevel.Info,
            ErrorSeverity.Warning => LogLevel.Warning,
            _ => LogLevel.Critical,
        };

        var diagnostics = new Dictionary<string, object?>(context.Diagnostics.Count + 5)
        {
            ["action"] = context.ActionName,
            ["correlation_id"] = context.CorrelationId,
            ["code"] = context.Code,
            ["layer"] = context.Layer,
            ["user_id"] = context.Identity?.UserId,
        };

        foreach (var pair in context.Diagnostics)
        {
            // Prefixed, so a module's diagnostic key can never overwrite one of
            // the kernel's fields above — a module that happens to use "code"
            // would otherwise rewrite the field a log query filters on.
            diagnostics["ctx." + pair.Key] = pair.Value;
        }

        _logger.Exception(level, $"Action [{context.ActionName}] failed", context.Exception, diagnostics);

        return Task.CompletedTask;
    }
}
