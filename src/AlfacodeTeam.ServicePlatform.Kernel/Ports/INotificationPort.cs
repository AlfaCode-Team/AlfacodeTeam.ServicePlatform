using System;
using System.Threading;
using System.Threading.Tasks;

namespace AlfacodeTeam.ServicePlatform.Ports;

/// <summary>Something to tell the user that does not require them to be looking.</summary>
public sealed record Notification
{
    /// <summary>The headline. Short — a toast truncates.</summary>
    public required string Title { get; init; }

    /// <summary>The detail.</summary>
    public string Body { get; init; } = string.Empty;

    /// <summary>How to present it.</summary>
    public DialogSeverity Severity { get; init; } = DialogSeverity.Info;

    /// <summary>
    /// The action to dispatch if the user clicks the notification. <c>null</c> for
    /// one that is purely informational.
    /// </summary>
    /// <remarks>
    /// An ACTION NAME, not a callback. A callback would have to survive the
    /// notification, which on Windows can outlive the window that raised it and,
    /// for a scheduled toast, the process itself. A name is just data: it survives
    /// a restart, and dispatching it goes through the same pipeline — security,
    /// filters and all — as a click on a button. A notification is not a way in
    /// past the gateway.
    /// </remarks>
    public string? OnClickAction { get; init; }

    /// <summary>The payload for <see cref="OnClickAction"/>.</summary>
    public object? OnClickPayload { get; init; }

    /// <summary>
    /// A grouping tag. A later notification with the same tag REPLACES the earlier
    /// one rather than stacking.
    /// </summary>
    /// <remarks>
    /// Worth using for anything progress-shaped. A sync that reports each of forty
    /// files without a tag produces forty toasts, which is how a user turns
    /// notifications off for the whole application.
    /// </remarks>
    public string? Tag { get; init; }
}

/// <summary>
/// Telling the user something outside the window they are looking at — a toast, a
/// tray balloon, a badge.
/// </summary>
/// <remarks>
/// <para>
/// This is the desktop replacement for the PHP kernel's <c>MailPort</c> and
/// <c>SmsPort</c>. The purpose is the same — reach a person who is not watching
/// the thing that happened — but on the desktop they are at the machine, so the
/// channel is the OS notification centre rather than a network.
/// </para>
/// <para>
/// BEST EFFORT, AND IT NEVER THROWS FOR BEING UNAVAILABLE. Notifications can be
/// disabled by the user, by group policy, or by focus assist, and the application
/// may not be a packaged app at all. None of that is an error the caller can do
/// anything about, so a notification that cannot be shown is simply not shown.
/// Use <see cref="IsAvailableAsync"/> when you need to know in advance — for
/// instance to fall back to an in-window banner.
/// </para>
/// <para>
/// NOT FOR ANYTHING THE USER MUST SEE. A toast is transient and may never be
/// displayed. If the operation cannot continue without an answer, that is
/// <see cref="IDialogPort"/>.
/// </para>
/// </remarks>
public interface INotificationPort
{
    /// <summary>Show a notification. Returns when it has been handed to the OS, not when it is seen.</summary>
    Task NotifyAsync(Notification notification, CancellationToken cancellationToken = default);

    /// <summary>Can notifications actually be shown right now?</summary>
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);

    /// <summary>Withdraw any notification carrying this tag.</summary>
    Task ClearAsync(string tag, CancellationToken cancellationToken = default);
}
