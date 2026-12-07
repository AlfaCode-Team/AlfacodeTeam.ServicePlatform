using System.Diagnostics;

namespace KernelTests.Harness;

/// <summary>
/// Runs the registered tests in order, isolates each failure, and prints a report
/// grouped by area. Returns the process exit code.
/// </summary>
public static class TestRunner
{
    public const int Passed = 0;
    public const int Failed = 1;
    public const int NothingMatched = 2;

    /// <param name="filter">
    /// Optional case-insensitive substring of the area or test name. Null runs everything.
    /// </param>
    public static async Task<int> RunAsync(TestRegistry registry, string? filter, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(output);

        var selected = registry.Cases
            .Where(test => filter is null
                || test.Area.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || test.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (selected.Length == 0)
        {
            output.WriteLine($"No test matched [{filter}].");
            return NothingMatched;
        }

        var failures = new List<(TestCase Test, Exception Error)>();
        var passed = 0;
        string? currentArea = null;
        var overall = Stopwatch.StartNew();

        foreach (var test in selected)
        {
            if (test.Area != currentArea)
            {
                currentArea = test.Area;
                output.WriteLine();
                output.WriteLine(currentArea);
            }

            var timer = Stopwatch.StartNew();

            try
            {
                await test.Body().ConfigureAwait(false);
                passed++;
                output.WriteLine($"  PASS  {test.Name}  ({timer.ElapsedMilliseconds} ms)");
            }
            catch (Exception error)
            {
                failures.Add((test, error));
                output.WriteLine($"  FAIL  {test.Name}  ({timer.ElapsedMilliseconds} ms)");
                output.WriteLine(Indent(error.ToString(), "        "));
            }
        }

        output.WriteLine();
        output.WriteLine(new string('-', 60));
        output.WriteLine($"Total {selected.Length}   Passed {passed}   Failed {failures.Count}   ({overall.Elapsed.TotalSeconds:0.00} s)");

        if (failures.Count > 0)
        {
            output.WriteLine();
            output.WriteLine("Failed:");
            foreach (var (test, error) in failures)
            {
                output.WriteLine($"  - {test.Area} :: {test.Name}");
                output.WriteLine($"      {error.GetType().Name}: {FirstLine(error.Message)}");
            }
        }

        return failures.Count == 0 ? Passed : Failed;
    }

    private static string Indent(string text, string prefix) =>
        string.Join(Environment.NewLine, text.Split('\n').Select(line => prefix + line.TrimEnd('\r')));

    private static string FirstLine(string text)
    {
        var cut = text.IndexOfAny(new[] { '\r', '\n' });
        return cut < 0 ? text : text[..cut];
    }
}
