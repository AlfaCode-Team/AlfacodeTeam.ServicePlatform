using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AlfacodeTeam.ServicePlatform.Ports;

/// <summary>How a message should be presented.</summary>
public enum DialogSeverity
{
    Info = 0,
    Success = 1,
    Warning = 2,
    Error = 3,
}

/// <summary>What a file picker should offer.</summary>
public sealed record FilePickRequest
{
    /// <summary>The dialog title.</summary>
    public required string Title { get; init; }

    /// <summary>
    /// Extension filters, description to patterns —
    /// <c>["Spreadsheets"] = ["*.xlsx", "*.csv"]</c>. Empty offers everything.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Filters { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>(0);

    /// <summary>Where to open. <c>null</c> lets the OS choose, which is usually right.</summary>
    public string? InitialDirectory { get; init; }

    /// <summary>A pre-filled file name, for a save dialog.</summary>
    public string? SuggestedFileName { get; init; }
}

/// <summary>
/// Asking the user something, without knowing what a window is.
/// </summary>
/// <remarks>
/// <para>
/// THIS PORT HAS NO COUNTERPART IN THE PHP KERNEL, and it is the one a desktop
/// application cannot do without. On a server, "ask the user" is not an operation:
/// a request arrives with every answer already in it. On the desktop the user is
/// present for the whole operation, so an import genuinely needs to ask "this file
/// has 12 rows that already exist — overwrite them?" halfway through.
/// </para>
/// <para>
/// Without a port for it, that question is asked by referencing a UI framework
/// from the service layer, and the service becomes untestable and unusable from a
/// background job in one stroke. With it, the service asks an interface, the WPF
/// adapter shows a dialog, and the test adapter answers "yes" — which also means
/// the awkward path finally has a test.
/// </para>
/// <para>
/// NEVER CALL THIS INSIDE A TRANSACTION. A dialog waits for a person. A
/// transaction that is open while it waits holds its locks for as long as the user
/// takes to come back from lunch, and on a shared database that is an outage with
/// a human cause. Gather every answer BEFORE
/// <c>TransactionManager.BeginAsync</c>, or commit, ask, and start a second
/// transaction.
/// </para>
/// <para>
/// AN ADAPTER MUST MARSHAL TO THE UI THREAD ITSELF. These methods are called from
/// whatever thread the action is running on, which is not the UI thread. The
/// adapter is the only part of the application that knows a dispatcher exists, so
/// it is the part that must use one.
/// </para>
/// <para>
/// EVERY METHOD IS CANCELLABLE, AND CANCELLATION MEANS "THE USER DID NOT ANSWER".
/// A dialog whose owning window closes, or whose action is cancelled, must throw
/// <see cref="OperationCanceledException"/> rather than returning a default — a
/// cancelled confirmation that returns <c>false</c> is indistinguishable from the
/// user clicking No, and a cancelled one that returns <c>true</c> is a deletion
/// nobody authorised.
/// </para>
/// </remarks>
public interface IDialogPort
{
    /// <summary>Ask a yes/no question. <c>true</c> means the user confirmed.</summary>
    Task<bool> ConfirmAsync(
        string title,
        string message,
        string confirmLabel = "OK",
        string cancelLabel = "Cancel",
        DialogSeverity severity = DialogSeverity.Info,
        CancellationToken cancellationToken = default);

    /// <summary>Tell the user something. Returns when they have acknowledged it.</summary>
    Task AlertAsync(
        string title,
        string message,
        DialogSeverity severity = DialogSeverity.Info,
        CancellationToken cancellationToken = default);

    /// <summary>Ask for a line of text. <c>null</c> means the user declined to give one.</summary>
    Task<string?> PromptAsync(
        string title,
        string message,
        string? initialValue = null,
        CancellationToken cancellationToken = default);

    /// <summary>Ask the user to choose one existing file. <c>null</c> means they chose none.</summary>
    Task<string?> PickFileAsync(FilePickRequest request, CancellationToken cancellationToken = default);

    /// <summary>Ask the user to choose several existing files. Empty means they chose none.</summary>
    Task<IReadOnlyList<string>> PickFilesAsync(FilePickRequest request, CancellationToken cancellationToken = default);

    /// <summary>Ask the user to choose a folder. <c>null</c> means they chose none.</summary>
    Task<string?> PickFolderAsync(
        string title,
        string? initialDirectory = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ask the user where to save. <c>null</c> means they cancelled.
    /// </summary>
    /// <remarks>
    /// Returns a path and writes nothing. The caller writes the file, so the
    /// adapter never needs to know what is being saved — and a failed write is
    /// reported by the layer that attempted it.
    /// </remarks>
    Task<string?> PickSaveLocationAsync(FilePickRequest request, CancellationToken cancellationToken = default);
}
