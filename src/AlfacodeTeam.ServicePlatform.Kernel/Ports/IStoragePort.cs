using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AlfacodeTeam.ServicePlatform.Ports;

/// <summary>
/// File storage the application owns: attachments, exports, generated documents,
/// cached artwork.
/// </summary>
/// <remarks>
/// <para>
/// A LOGICAL PATH, NOT A FILESYSTEM PATH. Every method takes a path relative to
/// the store's own root, and the adapter decides where that is — the user's
/// AppData, a shared network folder, an encrypted container. A service that builds
/// an absolute path has pinned itself to one layout, which is the thing that makes
/// "move the attachments to the server" a rewrite instead of a configuration
/// change.
/// </para>
/// <para>
/// STREAMS FOR ANYTHING THAT COULD BE LARGE. <see cref="OpenReadAsync"/> and
/// <see cref="WriteAsync(string, Stream, bool, CancellationToken)"/> exist so a
/// 2GB video never has to exist in memory, which matters more on a desktop with
/// 8GB of RAM shared with a browser than on a server sized for its load. The
/// caller disposes what it is handed.
/// </para>
/// <para>
/// <see cref="TryGetLocalPath"/> IS THE DESKTOP-SPECIFIC ONE, replacing the PHP
/// port's <c>temporaryUrl</c>. A web application hands the browser a signed URL; a
/// desktop application hands the OS a path, so that "Open in Excel", "Reveal in
/// Explorer" and drag-and-drop work. It returns <c>null</c> for a store with no
/// local representation (a remote share, a database blob), and a caller that gets
/// <c>null</c> must copy the bytes to a temporary file instead of assuming.
/// </para>
/// </remarks>
public interface IStoragePort
{
    /// <summary>
    /// Write bytes, returning the logical path they were stored at.
    /// </summary>
    /// <param name="path">The logical path, including file name.</param>
    /// <param name="contents">The bytes.</param>
    /// <param name="overwrite">
    /// <c>false</c> (the default) fails if something is already there, rather than
    /// destroying it. Overwriting is the kind of thing that should have to be
    /// asked for by name.
    /// </param>
    Task<string> WriteAsync(
        string path,
        ReadOnlyMemory<byte> contents,
        bool overwrite = false,
        CancellationToken cancellationToken = default);

    /// <summary>Write from a stream, returning the logical path. The caller disposes the stream.</summary>
    Task<string> WriteAsync(
        string path,
        Stream contents,
        bool overwrite = false,
        CancellationToken cancellationToken = default);

    /// <summary>Read the whole file.</summary>
    Task<ReadOnlyMemory<byte>> ReadAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Open the file for reading. The CALLER disposes the stream.</summary>
    Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Does it exist?</summary>
    Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>How big is it, in bytes?</summary>
    Task<long> SizeAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Delete it. Returns <c>false</c> when it was not there.</summary>
    Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Copy within the store.</summary>
    Task CopyAsync(string from, string to, bool overwrite = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// The real filesystem path, when the store has one, for handing to the OS.
    /// <c>null</c> when it does not.
    /// </summary>
    /// <remarks>
    /// Synchronous and non-throwing: it answers a question about the store's
    /// NATURE, not about a particular file, so it needs no I/O and cannot fail.
    /// A non-null result does not promise the file exists.
    /// </remarks>
    string? TryGetLocalPath(string path);
}
