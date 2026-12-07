using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Error.Notifiers;
using AlfacodeTeam.ServicePlatform.Exceptions;

namespace AlfacodeTeam.ServicePlatform.Error;

/// <summary>
/// Routes a failure to the notifiers configured for its severity, with a fallback
/// that always runs.
/// </summary>
/// <remarks>
/// <para>
/// THE FALLBACK IS THE WHOLE DESIGN. Notifiers fail: the network is down, the
/// database is the thing that broke, the webhook URL expired. So one notifier is
/// nominated as the fallback and runs for EVERY failure regardless of the rules,
/// and it is chosen to be the one with the fewest dependencies — a local file.
/// The result is that a failure can be lost only if the disk is unwritable.
/// </para>
/// <para>
/// NOTIFIER FAILURES ARE ISOLATED. One notifier throwing must not stop the others,
/// and must never replace the application's original exception with its own —
/// which would discard the actual cause in favour of a logging bug.
/// </para>
/// <para>
/// IT CLASSIFIES NOTHING. <see cref="ErrorClassifier"/> decides what a failure
/// means; this decides who hears about it. Keeping those apart is what lets the
/// UI-facing result and the operator-facing record be built from one classification
/// instead of two that can disagree.
/// </para>
/// </remarks>
public sealed class ErrorPipeline
{
    private readonly IErrorNotifier[] _notifiers;
    private readonly IErrorNotifier _fallback;
    private readonly IReadOnlyDictionary<ErrorSeverity, IReadOnlyList<string>> _rules;

    private ErrorPipeline(
        IErrorNotifier[] notifiers,
        IErrorNotifier fallback,
        IReadOnlyDictionary<ErrorSeverity, IReadOnlyList<string>> rules)
    {
        _notifiers = notifiers;
        _fallback = fallback;
        _rules = rules;
    }

    /// <summary>
    /// The default pipeline: a local file, for everything.
    /// </summary>
    /// <remarks>
    /// What an application gets when it configures nothing. It is deliberately
    /// useful on its own — a desktop application with no configured error
    /// reporting still writes a complete record to the user's machine, which is
    /// the minimum needed to diagnose anything after the fact.
    /// </remarks>
    public static ErrorPipeline Default(string? logFilePath = null)
    {
        var file = new FileNotifier(logFilePath);

        return new ErrorPipeline(
            Array.Empty<IErrorNotifier>(),
            file,
            DefaultRules);
    }

    /// <summary>Start building a pipeline from a set of notifiers.</summary>
    public static ErrorPipeline WithNotifiers(params IErrorNotifier[] notifiers)
    {
        ArgumentNullException.ThrowIfNull(notifiers);

        var kept = notifiers.Where(static n => n is not null).ToArray();
        var duplicate = kept
            .GroupBy(static n => n.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(static g => g.Count() > 1);

        if (duplicate is not null)
        {
            throw new ArgumentException(
                $"Two notifiers both call themselves \"{duplicate.Key}\". The routing rules address "
                + "notifiers by name, so one of them could never be selected.",
                nameof(notifiers));
        }

        return new ErrorPipeline(kept, new FileNotifier(), DefaultRules);
    }

    /// <summary>
    /// Nominate the notifier that runs for EVERY failure, whatever the rules say.
    /// </summary>
    /// <remarks>
    /// Choose the one with the fewest moving parts. A fallback that needs the
    /// network is not a fallback.
    /// </remarks>
    public ErrorPipeline Fallback(IErrorNotifier notifier)
    {
        ArgumentNullException.ThrowIfNull(notifier);
        return new ErrorPipeline(_notifiers, notifier, _rules);
    }

    /// <summary>
    /// Which notifiers hear about which severities, by notifier name.
    /// </summary>
    /// <remarks>
    /// A name that matches no notifier is a configuration mistake and is rejected
    /// here rather than silently doing nothing — a rule that routes critical
    /// failures to a notifier whose name was misspelled looks configured and
    /// reports nothing.
    /// </remarks>
    public ErrorPipeline Rules(IReadOnlyDictionary<ErrorSeverity, IReadOnlyList<string>> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);

        var known = new HashSet<string>(
            _notifiers.Select(static n => n.Name).Append(_fallback.Name),
            StringComparer.OrdinalIgnoreCase);

        var unknown = rules.Values
            .SelectMany(static names => names)
            .Where(name => !known.Contains(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (unknown.Length > 0)
        {
            throw new ArgumentException(
                $"Error routing rules name notifiers that do not exist: {string.Join(", ", unknown)}.\n"
                + $"Registered notifiers: {string.Join(", ", known.OrderBy(static n => n, StringComparer.Ordinal))}.",
                nameof(rules));
        }

        return new ErrorPipeline(_notifiers, _fallback, rules);
    }

    /// <summary>The nominated fallback notifier.</summary>
    public IErrorNotifier FallbackNotifier => _fallback;

    /// <summary>Every notifier, the fallback included.</summary>
    public IReadOnlyList<IErrorNotifier> Notifiers => _notifiers.Append(_fallback).ToArray();

    /// <summary>
    /// Report a failure to everyone who should hear about it.
    /// </summary>
    /// <remarks>
    /// Never throws. The caller is already handling a failure and has an exception
    /// to return; a second one from here would hide it.
    /// </remarks>
    public async Task ReportAsync(ErrorContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var selected = _rules.TryGetValue(context.Severity, out var names)
            ? names
            : Array.Empty<string>();

        foreach (var notifier in _notifiers)
        {
            if (!selected.Contains(notifier.Name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            await SafeNotifyAsync(notifier, context, cancellationToken).ConfigureAwait(false);
        }

        // ALWAYS, and last — so that if a configured notifier threw, the record
        // still lands somewhere, and lands after whatever partial output the
        // failing notifier produced.
        await SafeNotifyAsync(_fallback, context, cancellationToken).ConfigureAwait(false);
    }

    private static async Task SafeNotifyAsync(
        IErrorNotifier notifier,
        ErrorContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            await notifier.NotifyAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Isolated and swallowed. A notifier is not allowed to turn the
            // application's failure into its own, and there is nowhere left to
            // report a reporting failure.
        }
    }

    private static readonly IReadOnlyDictionary<ErrorSeverity, IReadOnlyList<string>> DefaultRules =
        new Dictionary<ErrorSeverity, IReadOnlyList<string>>(3)
        {
            // Every severity routes to "log" when a logger notifier is installed,
            // and the fallback file notifier runs regardless. Names that match no
            // installed notifier are simply not selected — the Rules() guard
            // rejects unknown names only for rules the APPLICATION supplies, so
            // these defaults stay valid whether or not a logger is bound.
            [ErrorSeverity.Info] = new[] { "log" },
            [ErrorSeverity.Warning] = new[] { "log" },
            [ErrorSeverity.Critical] = new[] { "log", "database" },
        };
}
