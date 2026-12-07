using System;
using System.Collections.Generic;

namespace AlfacodeTeam.ServicePlatform.Ports;

/// <summary>How serious a log record is.</summary>
public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Notice = 2,
    Warning = 3,
    Error = 4,
    Critical = 5,
}

/// <summary>
/// Application logging. The kernel defines the contract; an adapter implements it.
/// </summary>
/// <remarks>
/// <para>
/// SYNCHRONOUS, UNLIKE EVERY OTHER PORT. Logging is called from <c>catch</c>
/// blocks, from <c>finally</c> blocks, and from the error pipeline itself — places
/// where there may be no <c>await</c> available and no sensible way to handle a
/// failure. An async logger would have to be either awaited in those places
/// (often impossible) or fired and forgotten (which loses exactly the records
/// that matter, because the process is usually about to end). An adapter that
/// wants to batch or write off-thread does so behind this interface.
/// </para>
/// <para>
/// A LOGGER MUST NOT THROW. It is called while handling a failure; a logger that
/// throws replaces the original exception with its own, which is how the cause of
/// an outage gets lost. An adapter that cannot write swallows and moves on.
/// </para>
/// </remarks>
public interface ILoggerPort
{
    /// <summary>Write a record.</summary>
    /// <param name="context">
    /// Structured detail. Keys are stable names a log query can filter on. Do not
    /// put secrets here: a record may be written to a file or shipped off the
    /// machine.
    /// </param>
    void Log(LogLevel level, string message, IReadOnlyDictionary<string, object?>? context = null);

    /// <summary>Should a record at this level be built at all?</summary>
    /// <remarks>
    /// Lets a caller skip assembling an expensive context dictionary that the
    /// adapter would discard. Worth checking in a tight loop, pointless anywhere
    /// else.
    /// </remarks>
    bool IsEnabled(LogLevel level);
}

/// <summary>Convenience wrappers over <see cref="ILoggerPort.Log"/>.</summary>
public static class LoggerPortExtensions
{
    public static void Debug(this ILoggerPort logger, string message, IReadOnlyDictionary<string, object?>? context = null) =>
        logger.Log(LogLevel.Debug, message, context);

    public static void Info(this ILoggerPort logger, string message, IReadOnlyDictionary<string, object?>? context = null) =>
        logger.Log(LogLevel.Info, message, context);

    public static void Notice(this ILoggerPort logger, string message, IReadOnlyDictionary<string, object?>? context = null) =>
        logger.Log(LogLevel.Notice, message, context);

    public static void Warning(this ILoggerPort logger, string message, IReadOnlyDictionary<string, object?>? context = null) =>
        logger.Log(LogLevel.Warning, message, context);

    public static void Error(this ILoggerPort logger, string message, IReadOnlyDictionary<string, object?>? context = null) =>
        logger.Log(LogLevel.Error, message, context);

    public static void Critical(this ILoggerPort logger, string message, IReadOnlyDictionary<string, object?>? context = null) =>
        logger.Log(LogLevel.Critical, message, context);

    /// <summary>Log an exception with its type, message and the layer that raised it.</summary>
    public static void Exception(
        this ILoggerPort logger,
        LogLevel level,
        string message,
        Exception exception,
        IReadOnlyDictionary<string, object?>? context = null)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var merged = new Dictionary<string, object?>((context?.Count ?? 0) + 3);
        if (context is not null)
        {
            foreach (var pair in context)
            {
                merged[pair.Key] = pair.Value;
            }
        }

        merged["exception"] = exception.GetType().FullName;
        merged["exception_message"] = exception.Message;
        merged["stack_trace"] = exception.StackTrace;

        logger.Log(level, message, merged);
    }
}

/// <summary>
/// A logger that discards everything.
/// </summary>
/// <remarks>
/// Used where a logger is genuinely optional and a null check at every call site
/// would be worse. It is NOT the kernel's default: the event bus and the error
/// pipeline take a NULLABLE logger instead, deliberately, because an exception
/// that is both swallowed and silently unlogged is indistinguishable from an event
/// that never happened — and defaulting to a null logger is exactly how a
/// codebase arrives at that state without anyone choosing it.
/// </remarks>
public sealed class NullLogger : ILoggerPort
{
    private NullLogger()
    {
    }

    /// <summary>The shared instance.</summary>
    public static NullLogger Instance { get; } = new();

    public void Log(LogLevel level, string message, IReadOnlyDictionary<string, object?>? context = null)
    {
    }

    public bool IsEnabled(LogLevel level) => false;
}
