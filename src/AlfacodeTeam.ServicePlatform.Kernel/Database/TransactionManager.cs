using System;
using System.Threading;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Ports;

namespace AlfacodeTeam.ServicePlatform.Database;

/// <summary>
/// A nesting-aware wrapper over <see cref="IDatabasePort"/> transactions.
/// </summary>
/// <remarks>
/// <para>
/// WHAT THE NESTING IS FOR. Services compose: an invoice service that also calls
/// the payment service would, without this, have the inner service commit halfway
/// through the outer one's unit of work — so a later failure in the outer service
/// could no longer roll back what the inner one wrote. Counting depth and
/// committing only at zero means each service can be written as if it owns the
/// transaction, and composing them is still one atomic unit.
/// </para>
/// <para>
/// ANY ROLLBACK UNWINDS EVERYTHING. There is no partial rollback, because there is
/// no savepoint: an inner failure aborts the whole unit of work. That is the
/// conservative reading and the right default — the alternative silently commits
/// part of an operation the caller believes failed.
/// </para>
/// <para>
/// PER ACTION, NEVER SHARED. The kernel binds one of these into each action's
/// container. Sharing one across actions would mean one action's rollback
/// discarding another's writes — and in a long-lived desktop process, with two
/// windows open, that is not hypothetical.
/// </para>
/// <para>
/// THE DEPTH COUNTER IS NOT THREAD-SAFE, AND MUST NOT BE MADE SO. It is not an
/// oversight: one unit of work is one logical flow. If two <c>Task</c>s were to
/// share a manager and interleave their <c>begin</c>/<c>commit</c> calls, making
/// the counter atomic would turn a crash into a silent mis-commit — the outer
/// commit firing while the other flow still believed it was inside the
/// transaction. Two concurrent units of work need two connections, which means two
/// managers.
/// </para>
/// </remarks>
public sealed class TransactionManager
{
    private readonly IDatabasePort _database;
    private int _depth;

    public TransactionManager(IDatabasePort database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <summary>Is a unit of work open?</summary>
    public bool InTransaction => _depth > 0;

    /// <summary>How deeply nested the current unit of work is. Diagnostic.</summary>
    public int Depth => _depth;

    /// <summary>Open a unit of work, or join the one already open.</summary>
    public async Task BeginAsync(CancellationToken cancellationToken = default)
    {
        if (_depth == 0)
        {
            await _database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        }

        _depth++;
    }

    /// <summary>
    /// Close this level. The actual commit happens only when the OUTERMOST level
    /// closes.
    /// </summary>
    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (_depth == 0)
        {
            throw new InvalidOperationException(
                "CommitAsync() was called with no transaction open. Either BeginAsync() was never "
                + "called, or a rollback has already unwound the stack — in which case the catch block "
                + "that rolled back should not fall through to a commit.");
        }

        _depth--;

        if (_depth == 0)
        {
            await _database.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Abandon the entire unit of work, however deeply nested.
    /// </summary>
    /// <remarks>
    /// Safe to call when nothing is open, so a <c>catch</c> block never has to
    /// check first — and therefore never skips the rollback because the check was
    /// written wrong.
    /// </remarks>
    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        if (_depth == 0)
        {
            return;
        }

        _depth = 0;

        if (_database.InTransaction)
        {
            // CancellationToken.None, not the caller's. A rollback runs on the
            // failure path, and the failure is frequently the cancellation itself:
            // passing a token that is already cancelled would abandon the rollback
            // and leave the transaction open until the connection dropped.
            await _database.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}
