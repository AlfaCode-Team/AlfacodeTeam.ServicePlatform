using System;
using System.Threading;
using System.Threading.Tasks;

namespace AlfacodeTeam.ServicePlatform.Ports;

/// <summary>
/// A held mutual-exclusion lock. Dispose to release.
/// </summary>
/// <remarks>
/// <para>
/// A desktop application needs this more than a server does, not less. Two
/// windows of the same application, or two copies of it launched from two
/// shortcuts, will happily run the same import twice against the same local
/// database. A lock is how "only one of these at a time" is stated.
/// </para>
/// <para>
/// <see cref="IAsyncDisposable"/>, so a lock is released by <c>await using</c> and
/// is therefore released on the exception path too. A lock released only on the
/// happy path is worse than no lock: it is a deadlock that appears under exactly
/// the conditions nobody tested.
/// </para>
/// </remarks>
public interface ILock : IAsyncDisposable
{
    /// <summary>The key this lock holds.</summary>
    string Key { get; }

    /// <summary>Is it still held? False once released or expired.</summary>
    bool IsHeld { get; }

    /// <summary>
    /// Extend the lock's expiry. For a long operation that must not have its lock
    /// expire underneath it while it is still working.
    /// </summary>
    Task<bool> RenewAsync(TimeSpan extension, CancellationToken cancellationToken = default);
}

/// <summary>
/// Key/value caching, and the mutual exclusion that goes with it.
/// </summary>
/// <remarks>
/// A desktop adapter is usually in-process memory, which makes this port look
/// trivial — until the application has a second process (an updater, a background
/// sync, a second instance), at which point the same interface is implemented over
/// a file or a local service and nothing that uses it changes.
/// </remarks>
public interface ICachePort
{
    /// <summary>Read a value, or <c>default</c> when absent.</summary>
    Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default);

    /// <summary>Write a value, with an optional expiry.</summary>
    Task<bool> SetAsync<T>(
        string key,
        T value,
        TimeSpan? timeToLive = null,
        CancellationToken cancellationToken = default);

    /// <summary>Is the key present and unexpired?</summary>
    Task<bool> HasAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Remove a key. Returns <c>false</c> when it was not there.</summary>
    Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Read, or compute and store.
    /// </summary>
    /// <remarks>
    /// The factory may run more than once under concurrency; this port does not
    /// promise single-flight. When computing twice is genuinely unacceptable
    /// (it is expensive, or it has a side effect), take a <see cref="ILock"/>
    /// around it — which is why that lives on this same port.
    /// </remarks>
    Task<T> RememberAsync<T>(
        string key,
        TimeSpan timeToLive,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken = default);

    /// <summary>Add to a counter and return the new value. Atomic.</summary>
    Task<long> IncrementAsync(string key, long by = 1, CancellationToken cancellationToken = default);

    /// <summary>Remove every key matching a glob-style pattern. Returns how many went.</summary>
    Task<int> DeletePatternAsync(string pattern, CancellationToken cancellationToken = default);

    /// <summary>Empty the cache.</summary>
    Task<bool> FlushAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Acquire a lock, waiting up to <paramref name="wait"/>.
    /// </summary>
    /// <returns>The held lock, or <c>null</c> if it could not be acquired in time.</returns>
    /// <remarks>
    /// Returns <c>null</c> rather than throwing, because failing to get a lock is
    /// an ordinary outcome a caller must handle — usually by telling the user the
    /// operation is already running. Throw
    /// <c>LockTimeoutException</c> yourself if the caller would rather not decide.
    /// </remarks>
    Task<ILock?> AcquireLockAsync(
        string key,
        TimeSpan timeToLive,
        TimeSpan wait = default,
        CancellationToken cancellationToken = default);
}
