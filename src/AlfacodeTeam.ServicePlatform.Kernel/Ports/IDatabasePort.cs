using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AlfacodeTeam.ServicePlatform.Ports;

/// <summary>Which engine is behind the port, for the rare query that must branch.</summary>
public enum DatabaseDriver
{
    Unknown = 0,
    Sqlite = 1,
    SqlServer = 2,
    MySql = 3,
    PostgreSql = 4,
}

/// <summary>One row, column name to value.</summary>
public interface IDataRow
{
    /// <summary>A column by name, or <c>null</c> when absent or SQL NULL.</summary>
    object? this[string column] { get; }

    /// <summary>A column as <typeparamref name="T"/>, or <paramref name="fallback"/>.</summary>
    T? Field<T>(string column, T? fallback = default);

    /// <summary>Is the column present in the result set?</summary>
    bool Has(string column);

    /// <summary>Every column name in this row.</summary>
    IReadOnlyCollection<string> Columns { get; }
}

/// <summary>
/// Relational persistence. The ONLY external dependency a repository is allowed.
/// </summary>
/// <remarks>
/// <para>
/// PARAMETERS ARE ALWAYS BOUND, NEVER INTERPOLATED. Every method takes a
/// parameter dictionary and there is deliberately no overload that takes a
/// formatted string. SQL injection is not prevented by a firewall layer or by
/// escaping helpers; it is prevented by never building a statement out of input,
/// and the shape of this interface is what makes the safe way the only way.
/// </para>
/// <para>
/// ASYNC THROUGHOUT, AND CANCELLABLE. This is the sharpest difference from the PHP
/// port, whose methods are synchronous because a PHP request has nothing else to
/// do while it waits. A desktop application does: it has a UI thread that must
/// keep painting. Every method takes a <see cref="CancellationToken"/> because the
/// user who started a slow report is sitting in front of it and may close the
/// window.
/// </para>
/// <para>
/// DRIVER-PORTABLE BY CONSTRUCTION. <see cref="UpsertAsync"/> exists so no
/// repository hand-writes <c>ON CONFLICT</c> or <c>MERGE</c>; the adapter compiles
/// the right dialect. Branch on <see cref="Driver"/> only when there is genuinely
/// no portable spelling, and prefer computing in C# and binding the result.
/// </para>
/// <para>
/// BIND THE ADAPTER AS A SINGLETON, OR TRANSACTIONS DO NOT HOLD. A transaction
/// lives on a CONNECTION, so <c>BeginTransactionAsync</c> and the writes that
/// follow must reach the same adapter instance. Bound transiently — a fresh
/// connection per resolution — every statement runs on its own connection
/// outside the transaction the caller thinks it opened: the writes commit
/// individually, the rollback rolls back nothing, and the only symptom is
/// half-written data after a failure. Bind it with
/// <c>WithPorts</c> (application-lifetime) or as a per-action singleton, never
/// transiently.
/// </para>
/// <para>
/// A REPOSITORY TRANSLATES EVERY DRIVER EXCEPTION. Nothing from
/// <c>System.Data</c> or a vendor package may escape the repository layer: catch
/// it and throw <c>RepositoryException</c>. An adapter that lets
/// <c>SqlException</c> through has handed a schema dump to whatever renders the
/// error — which on the desktop is a dialog on the user's screen.
/// </para>
/// </remarks>
public interface IDatabasePort
{
    /// <summary>Which engine is behind this port.</summary>
    DatabaseDriver Driver { get; }

    /// <summary>Run a query and return every row.</summary>
    Task<IReadOnlyList<IDataRow>> QueryAsync(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default);

    /// <summary>Run a query and return the first row, or <c>null</c>.</summary>
    Task<IDataRow?> QueryOneAsync(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default);

    /// <summary>Run a query and return the first column of the first row.</summary>
    Task<T?> ScalarAsync<T>(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default);

    /// <summary>Run a statement and return the number of rows affected.</summary>
    Task<int> ExecuteAsync(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Portable, atomic insert-or-update.
    /// </summary>
    /// <param name="table">The table name. A literal — never interpolated input.</param>
    /// <param name="values">Column to value for the row being written.</param>
    /// <param name="conflictColumns">The columns that identify an existing row.</param>
    /// <param name="updateColumns">
    /// <c>null</c> updates every non-conflict column; an EMPTY list inserts only
    /// if absent and leaves an existing row alone; a subset updates just those.
    /// </param>
    Task<int> UpsertAsync(
        string table,
        IReadOnlyDictionary<string, object?> values,
        IReadOnlyList<string> conflictColumns,
        IReadOnlyList<string>? updateColumns = null,
        CancellationToken cancellationToken = default);

    /// <summary>The id generated by the last insert on this connection.</summary>
    Task<string> LastInsertIdAsync(string? sequence = null, CancellationToken cancellationToken = default);

    /// <summary>Open a transaction. Prefer <c>TransactionManager</c>, which handles nesting.</summary>
    Task BeginTransactionAsync(CancellationToken cancellationToken = default);

    /// <summary>Commit the open transaction.</summary>
    Task CommitAsync(CancellationToken cancellationToken = default);

    /// <summary>Roll back the open transaction.</summary>
    Task RollbackAsync(CancellationToken cancellationToken = default);

    /// <summary>Is a transaction open on this connection?</summary>
    bool InTransaction { get; }
}
