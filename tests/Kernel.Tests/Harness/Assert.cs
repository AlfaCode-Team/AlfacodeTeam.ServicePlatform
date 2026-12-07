namespace KernelTests.Harness;

/// <summary>
/// The assertion surface every test uses. Each failure throws
/// <see cref="AssertionFailedException"/>; nothing here depends on a test framework.
/// </summary>
public static class Assert
{
    public static void True(bool condition, string? message = null)
    {
        if (!condition)
        {
            throw Problem("Expected true but was false.", message);
        }
    }

    public static void False(bool condition, string? message = null)
    {
        if (condition)
        {
            throw Problem("Expected false but was true.", message);
        }
    }

    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (EqualityComparer<T>.Default.Equals(expected, actual))
        {
            return;
        }

        throw Problem($"Expected <{Show(expected)}> but was <{Show(actual)}>.", message);
    }

    /// <summary>Element-by-element comparison. Order matters; that is the point.</summary>
    public static void SequenceEqual<T>(IEnumerable<T> expected, IEnumerable<T> actual, string? message = null)
    {
        var left = expected.ToArray();
        var right = actual.ToArray();

        if (left.SequenceEqual(right))
        {
            return;
        }

        throw Problem(
            $"Expected [{string.Join(", ", left.Select(item => Show(item)))}] but was [{string.Join(", ", right.Select(item => Show(item)))}].",
            message);
    }

    public static T NotNull<T>(T? value, string? message = null) where T : class
    {
        if (value is null)
        {
            throw Problem("Expected a value but was null.", message);
        }

        return value;
    }

    public static void Null<T>(T? value, string? message = null) where T : class
    {
        if (value is not null)
        {
            throw Problem($"Expected null but was <{Show(value)}>.", message);
        }
    }

    /// <summary>Run <paramref name="action"/>, require it to throw <typeparamref name="TException"/>, and return it.</summary>
    /// <remarks>
    /// A subclass of the expected type passes. A different type fails, and the
    /// message names what was thrown instead, which is usually the real bug.
    /// </remarks>
    public static TException Throws<TException>(Action action, string? message = null)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (Exception caught)
        {
            return Caught<TException>(caught, message);
        }

        throw Problem($"Expected {typeof(TException).Name} but nothing was thrown.", message);
    }

    /// <summary>
    /// Await <paramref name="action"/>, require it to throw <typeparamref name="TException"/>, and return it.
    /// </summary>
    /// <remarks>
    /// Required for any async method: a fault inside an <c>async</c> method is stored in
    /// the returned task, so a synchronous <see cref="Throws{TException}"/> never sees it.
    /// </remarks>
    public static async Task<TException> ThrowsAsync<TException>(Func<Task> action, string? message = null)
        where TException : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception caught)
        {
            return Caught<TException>(caught, message);
        }

        throw Problem($"Expected {typeof(TException).Name} but the operation completed.", message);
    }

    public static void Contains(string haystack, string needle, string? message = null)
    {
        if (haystack?.Contains(needle, StringComparison.Ordinal) != true)
        {
            throw Problem($"Expected <{Show(haystack)}> to contain <{needle}>.", message);
        }
    }

    public static void DoesNotContain(string haystack, string needle, string? message = null)
    {
        if (haystack?.Contains(needle, StringComparison.Ordinal) == true)
        {
            throw Problem($"Expected <{Show(haystack)}> not to contain <{needle}>.", message);
        }
    }

    public static void Fail(string reason) => throw Problem(reason, null);

    private static TException Caught<TException>(Exception caught, string? message)
        where TException : Exception
    {
        if (caught is TException expected)
        {
            return expected;
        }

        throw Problem(
            $"Expected {typeof(TException).Name} but {caught.GetType().Name} was thrown: {caught.Message}",
            message,
            caught);
    }

    private static AssertionFailedException Problem(string reason, string? message, Exception? inner = null) =>
        new(message is null ? reason : message + Environment.NewLine + "  " + reason, inner);

    private static string Show(object? value) => value switch
    {
        null => "null",
        string text => text,
        _ => value.ToString() ?? "null",
    };
}
