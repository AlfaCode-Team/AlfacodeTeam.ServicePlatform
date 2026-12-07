namespace KernelTests.Harness;

/// <summary>One named test, grouped under an area for the report.</summary>
public sealed record TestCase(string Area, string Name, Func<Task> Body);

/// <summary>
/// The explicit list of tests. Registration is by code, not reflection: a test that
/// is not registered does not run, and the list reads top to bottom in the report.
/// </summary>
public sealed class TestRegistry
{
    private readonly List<TestCase> _cases = new();
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);

    public IReadOnlyList<TestCase> Cases => _cases;

    /// <summary>Register a synchronous test.</summary>
    public void Add(string area, string name, Action body)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(area);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(body);

        Register(new TestCase(area, name, () =>
        {
            body();
            return Task.CompletedTask;
        }));
    }

    /// <summary>Register an asynchronous test.</summary>
    public void AddAsync(string area, string name, Func<Task> body)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(area);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(body);

        Register(new TestCase(area, name, body));
    }

    private void Register(TestCase test)
    {
        // Two tests with one name cannot be told apart in a failure report.
        if (!_keys.Add(test.Area + " :: " + test.Name))
        {
            throw new ArgumentException($"A test named [{test.Name}] is already registered in [{test.Area}].");
        }

        _cases.Add(test);
    }
}
