using AlfacodeTeam.ServicePlatform;
using AlfacodeTeam.ServicePlatform.Events.Contracts;
using AlfacodeTeam.ServicePlatform.Manifest;
using AlfacodeTeam.ServicePlatform.Config;
using AlfacodeTeam.ServicePlatform.Error;
using AlfacodeTeam.ServicePlatform.Ports;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;
using AlfacodeTeam.ServicePlatform.Security;
using AlfacodeTeam.ServicePlatform.Security.Contracts;

namespace KernelTests.Fixtures;

/// <summary>A port the fixtures bind into the core container, to observe what the pipeline did.</summary>
public interface IExecutionTrace
{
    void Record(string entry);
}

public sealed class ExecutionTrace : IExecutionTrace
{
    public List<string> Entries { get; } = new();

    public void Record(string entry) => Entries.Add(entry);
}

/// <summary>
/// A database that only counts transaction boundaries. Every other member is
/// unreachable from these tests, so it throws rather than pretending to work.
/// </summary>
public sealed class FakeDatabase : IDatabasePort
{
    public int Begins { get; private set; }

    public int Commits { get; private set; }

    public int Rollbacks { get; private set; }

    private bool _inTransaction;

    public DatabaseDriver Driver => DatabaseDriver.Sqlite;

    public bool InTransaction => _inTransaction;

    public Task BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        Begins++;
        _inTransaction = true;
        return Task.CompletedTask;
    }

    public Task CommitAsync(CancellationToken cancellationToken = default)
    {
        Commits++;
        _inTransaction = false;
        return Task.CompletedTask;
    }

    public Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        Rollbacks++;
        _inTransaction = false;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<IDataRow>> QueryAsync(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("FakeDatabase only counts transaction boundaries.");

    public Task<IDataRow?> QueryOneAsync(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("FakeDatabase only counts transaction boundaries.");

    public Task<T?> ScalarAsync<T>(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("FakeDatabase only counts transaction boundaries.");

    public Task<int> ExecuteAsync(
        string sql,
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("FakeDatabase only counts transaction boundaries.");

    public Task<int> UpsertAsync(
        string table,
        IReadOnlyDictionary<string, object?> values,
        IReadOnlyList<string> conflictColumns,
        IReadOnlyList<string>? updateColumns = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("FakeDatabase only counts transaction boundaries.");

    public Task<string> LastInsertIdAsync(string? sequence = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("FakeDatabase only counts transaction boundaries.");
}

public sealed class FakeDomainEvent : IDomainEvent
{
    public DateTimeOffset OccurredAt { get; } = new(2026, 10, 30, 0, 0, 0, TimeSpan.Zero);
}

public sealed class InvoiceCreated : IIntegrationEvent
{
    public string Name => "invoice.created";

    public string Version => "1.0";

    public DateTimeOffset OccurredAt { get; } = new(2026, 10, 30, 0, 0, 0, TimeSpan.Zero);

    public IReadOnlyDictionary<string, object?> Payload() => new Dictionary<string, object?>();
}

/// <summary>A security layer whose behaviour is supplied by the test.</summary>
public sealed class DelegateLayer : ISecurityLayer
{
    private readonly Func<ActionRequest, ValueTask<SecurityVerdict>> _check;

    public DelegateLayer(Func<ActionRequest, ValueTask<SecurityVerdict>> check)
    {
        _check = check;
    }

    public ValueTask<SecurityVerdict> CheckAsync(ActionRequest request, CancellationToken cancellationToken) =>
        _check(request);
}

/// <summary>
/// The fallback error notifier. Replacing the file fallback keeps every test from
/// writing to the real log directory.
/// </summary>
public sealed class RecordingNotifier : IErrorNotifier
{
    public string Name => "recording";

    public List<ErrorContext> Contexts { get; } = new();

    public Task NotifyAsync(ErrorContext context, CancellationToken cancellationToken)
    {
        Contexts.Add(context);
        return Task.CompletedTask;
    }
}

public static class TestSettings
{
    /// <summary>Settings from alternating key, value arguments. Never touches the process environment.</summary>
    public static DictionarySettingsSource Of(params string[] keyValues)
    {
        if (keyValues.Length % 2 != 0)
        {
            throw new ArgumentException("Pass key/value pairs.", nameof(keyValues));
        }

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < keyValues.Length; i += 2)
        {
            values[keyValues[i]] = keyValues[i + 1];
        }

        return new DictionarySettingsSource(values, "test settings");
    }
}

/// <summary>Builds kernels for the tests. Every kernel built here records errors instead of logging them.</summary>
public static class KernelFixture
{
    /// <summary>
    /// A fresh, UNBUILT kernel: settings isolated from the environment, the trace
    /// bound as a port, errors recorded instead of logged, and the given modules and actions.
    /// </summary>
    public static Kernel Configure(
        ExecutionTrace trace,
        RecordingNotifier notifier,
        Type[] modules,
        ApplicationAction[] actions,
        DictionarySettingsSource? settings = null,
        ISecurityLayer[]? layers = null)
    {
        var errors = ErrorPipeline
            .Default(Path.Combine(Path.GetTempPath(), "kernel-tests-unused.log"))
            .Fallback(notifier);

        var kernel = Kernel.Configure()
            .WithSettings(settings ?? TestSettings.Of())
            .WithPorts(ports => ports.Use<IExecutionTrace>(trace))
            .WithErrorPipeline(errors)
            .WithModules(modules)
            .WithActions(actions);

        if (layers is not null)
        {
            kernel.WithSecurity(layers);
        }

        return kernel;
    }

    /// <summary>A built kernel, ready to dispatch. Throws if the configuration does not boot.</summary>
    public static Kernel Create(
        ExecutionTrace trace,
        RecordingNotifier notifier,
        Type[] modules,
        ApplicationAction[] actions,
        DictionarySettingsSource? settings = null,
        ISecurityLayer[]? layers = null) =>
        Configure(trace, notifier, modules, actions, settings, layers).Build();

    public static ApplicationAction App(string name, Type controller, string method, params string[] filters) => new()
    {
        Name = name,
        Controller = controller,
        Method = method,
        Filters = filters,
    };
}
