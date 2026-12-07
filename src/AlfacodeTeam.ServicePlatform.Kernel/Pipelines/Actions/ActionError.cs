using System.Collections.Generic;

namespace AlfacodeTeam.ServicePlatform.Pipelines.Actions;

/// <summary>
/// The error envelope. One shape for every failure the kernel reports, mirroring
/// the PHP kernel's <c>{ "error": { code, message, requestId, fields } }</c>.
/// </summary>
/// <remarks>
/// <para>
/// One shape matters more on the desktop than it does over HTTP. A window binds
/// to <see cref="Message"/> and <see cref="Fields"/> once and then renders every
/// failure in the application — a repository timeout and a rejected form field
/// arrive through the same property, so no screen needs a second error path.
/// </para>
/// <para>
/// <see cref="Message"/> is for a person to read. It never carries a stack trace,
/// a SQL string or an exception type: those go to the
/// <see cref="Error.ErrorPipeline"/> notifiers, keyed by
/// <see cref="CorrelationId"/>, so a user can quote the id from a dialog and a
/// developer can find the full context in the log.
/// </para>
/// </remarks>
public sealed record ActionError
{
    /// <summary>
    /// A stable machine code: <c>invoice.not_found</c>, <c>security.denied</c>.
    /// UI code and tests branch on this, never on <see cref="Message"/>.
    /// </summary>
    public required string Code { get; init; }

    /// <summary>A human-readable sentence, safe to show a user.</summary>
    public required string Message { get; init; }

    /// <summary>
    /// The correlation id of the action that failed. Show it in the dialog: it is
    /// the only thing that links what the user saw to what the log recorded.
    /// </summary>
    public string CorrelationId { get; init; } = string.Empty;

    /// <summary>
    /// Field-level messages, present only on <see cref="ActionStatus.Invalid"/>.
    /// Keyed by the field name a form knows it by.
    /// </summary>
    public IReadOnlyDictionary<string, string> Fields { get; init; } =
        new Dictionary<string, string>(0);

    /// <summary>
    /// The layer that raised the failure (<c>service.invoice</c>,
    /// <c>repository.invoice</c>). Diagnostic only — never shown to a user.
    /// </summary>
    public string Layer { get; init; } = string.Empty;

    public override string ToString() =>
        CorrelationId.Length == 0 ? $"{Code}: {Message}" : $"{Code}: {Message} [{CorrelationId}]";
}
