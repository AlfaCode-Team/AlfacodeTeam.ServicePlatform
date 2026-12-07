using AlfacodeTeam.ServicePlatform.Ports;

namespace Sample.WebServer;

/// <summary>
/// The smallest useful <see cref="ILoggerPort"/>: one line per record, on stderr.
/// </summary>
/// <remarks>
/// STDERR, not stdout, so the access log can be piped somewhere without the
/// diagnostics going with it — and so a sample run in a terminal shows both.
/// </remarks>
internal sealed class ConsoleLogger(LogLevel minimum = LogLevel.Info) : ILoggerPort
{
    public bool IsEnabled(LogLevel level) => level >= minimum;

    public void Log(LogLevel level, string message, IReadOnlyDictionary<string, object?>? context = null)
    {
        if (!IsEnabled(level))
        {
            return;
        }

        var line = context is null || context.Count == 0
            ? $"[{level}] {message}"
            : $"[{level}] {message} {{{string.Join(", ", context.Select(pair => $"{pair.Key}={pair.Value}"))}}}";

        Console.Error.WriteLine(line);
    }
}
