namespace KernelTests.Harness;

/// <summary>
/// Thrown by <see cref="Assert"/> when a check does not hold. The runner reports the
/// message as the failure reason, so every message should say what was expected.
/// </summary>
public sealed class AssertionFailedException : Exception
{
    public AssertionFailedException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}
