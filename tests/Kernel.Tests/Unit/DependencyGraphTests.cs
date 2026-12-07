using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Loading;
using AlfacodeTeam.ServicePlatform.Manifest;
using KernelTests.Harness;

namespace KernelTests.Unit;

/// <summary>The runtime dependency calculator, built from hand-written compiled manifests.</summary>
public static class DependencyGraphTests
{
    private const string Area = "Dependency graph";

    public static void Register(TestRegistry r)
    {
        r.Add(Area, "a dependency is ordered before the module that requires it", () =>
        {
            var calculator = Calculator(
                ("a", new[] { "b" }),
                ("b", new[] { "c" }),
                ("c", Array.Empty<string>()));

            Assert.SequenceEqual(new[] { "c", "b", "a" }, calculator.Resolve("a").Domains);
        });

        r.Add(Area, "a cycle throws CircularDependencyException", () =>
        {
            var calculator = Calculator(
                ("a", new[] { "b" }),
                ("b", new[] { "a" }));

            var error = Assert.Throws<CircularDependencyException>(() => calculator.Resolve("a"));
            Assert.Contains(error.Message, "a -> b -> a");
        });

        r.Add(Area, "an unknown domain throws KernelException", () =>
        {
            var calculator = Calculator(("a", new[] { "ghost" }));

            Assert.Throws<KernelException>(() => calculator.Resolve("a"));
            Assert.Throws<KernelException>(() => calculator.Resolve("ghost"));
        });

        r.Add(Area, "additional domains are resolved with their transitive requires, not merely appended", () =>
        {
            var calculator = Calculator(
                ("a", Array.Empty<string>()),
                ("c", new[] { "d" }),
                ("d", Array.Empty<string>()));

            var graph = calculator.Resolve("a", new[] { "c" });

            Assert.SequenceEqual(new[] { "a", "d", "c" }, graph.Domains,
                "c's requirement d must be loaded, and before c");
        });
    }

    private static DependencyGraphCalculator Calculator(params (string Domain, string[] Requires)[] modules)
    {
        var services = new Dictionary<string, ServiceEntry>(StringComparer.Ordinal);

        foreach (var (domain, requires) in modules)
        {
            services[domain] = new ServiceEntry
            {
                Domain = domain,
                Name = domain,
                Requires = requires,
            };
        }

        return new DependencyGraphCalculator(new CompiledManifests(
            services,
            new Dictionary<string, CompiledAction>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal)));
    }
}
