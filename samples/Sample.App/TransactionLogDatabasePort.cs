using AlfacodeTeam.ServicePlatform.Ports;

namespace Sample.App;

/// <summary>
/// An IDatabasePort that stores nothing. It only records transaction boundaries,
/// so the console shows the service's BEGIN, COMMIT and ROLLBACK calls.
/// </summary>
/// <remarks>
/// The sample has no database, but the invoice module declares "ports":
/// ["IDatabasePort"] because its TransactionManager needs one. Without a binding,
/// the boot fails before any action runs. Any query or write throws, so nothing
/// can silently pretend to persist.
/// </remarks>
public sealed class TransactionLogDatabasePort : IDatabasePort
{
    private bool _inTransaction;

    public DatabaseDriver Driver => DatabaseDriver.Unknown;

    public bool InTransaction => _inTransaction;

    public Task BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        _inTransaction = true;
        Console.WriteLine("   [db] BEGIN");
        return Task.CompletedTask;
    }

    public Task CommitAsync(CancellationToken cancellationToken = default)
    {
        _inTransaction = false;
        Console.WriteLine("   [db] COMMIT");
        return Task.CompletedTask;
    }

    public Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        _inTransaction = false;
        Console.WriteLine("   [db] ROLLBACK");
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<IDataRow>> QueryAsync(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default) => throw Unsupported();

    public Task<IDataRow?> QueryOneAsync(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default) => throw Unsupported();

    public Task<T?> ScalarAsync<T>(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default) => throw Unsupported();

    public Task<int> ExecuteAsync(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default) => throw Unsupported();

    public Task<int> UpsertAsync(
        string table,
        IReadOnlyDictionary<string, object?> values,
        IReadOnlyList<string> conflictColumns,
        IReadOnlyList<string>? updateColumns = null,
        CancellationToken cancellationToken = default) => throw Unsupported();

    public Task<string> LastInsertIdAsync(string? sequence = null, CancellationToken cancellationToken = default) =>
        throw Unsupported();

    private static NotSupportedException Unsupported() =>
        new("TransactionLogDatabasePort stores nothing. Bind a real IDatabasePort adapter to persist data.");
}
