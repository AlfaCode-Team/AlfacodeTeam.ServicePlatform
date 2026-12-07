using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AlfacodeTeam.ServicePlatform.Ports;

/// <summary>
/// Per-user, persisted preferences: window sizes, the last folder used, a grid's
/// column order.
/// </summary>
/// <remarks>
/// <para>
/// THIS IS THE DESKTOP COUNTERPART OF <c>SessionPort</c>, and the difference
/// matters. A session is per-connection and expires; this is per-user and
/// persists across restarts, reinstalls and sometimes machines. So the things a
/// web application keeps in a session divide in two here: who you are belongs to
/// the <see cref="Security.Identity"/> resolved by a security layer at startup,
/// and what you prefer belongs here.
/// </para>
/// <para>
/// NOT CONFIGURATION. <c>ConfigRepository</c> is compiled at boot, immutable, and
/// decided by whoever deployed the application. This is mutable, written by the
/// user, and read at any time. A setting that an administrator must control is
/// configuration; a setting the user may change is this.
/// </para>
/// <para>
/// NEVER AUTHORITATIVE, AND NEVER SECRET. The backing store is a file or a
/// registry key under the user's own profile, which the user can edit. Storing
/// <c>IsAdministrator</c> here means the user can grant it to themselves with
/// Notepad. Storing a token or a password here means it is on disk in the clear
/// unless the adapter encrypts it, and the adapter cannot know which values
/// needed that. Permissions come from the identity; secrets go to the OS
/// credential store behind their own port.
/// </para>
/// </remarks>
public interface ISettingsPort
{
    /// <summary>Read a setting, or <paramref name="fallback"/> when absent.</summary>
    Task<T?> GetAsync<T>(string key, T? fallback = default, CancellationToken cancellationToken = default);

    /// <summary>Write a setting.</summary>
    Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default);

    /// <summary>Is the setting present? Distinguishes "absent" from "stored as null".</summary>
    Task<bool> HasAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Remove a setting.</summary>
    Task RemoveAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Every key, optionally limited to those starting with <paramref name="prefix"/>.</summary>
    Task<IReadOnlyCollection<string>> KeysAsync(string? prefix = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Flush pending writes to the backing store.
    /// </summary>
    /// <remarks>
    /// An adapter is free to buffer, because a grid that saves its column widths
    /// on every drag would otherwise write to disk sixty times a second. Call this
    /// when the application is closing. An adapter that does not buffer makes it a
    /// no-op, so calling it is always correct.
    /// </remarks>
    Task FlushAsync(CancellationToken cancellationToken = default);
}
