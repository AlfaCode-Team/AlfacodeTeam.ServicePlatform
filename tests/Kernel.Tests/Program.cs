using KernelTests.Harness;
using KernelTests.Unit;

// Usage:
//   dotnet run --project tests/Kernel.Tests              run every test
//   dotnet run --project tests/Kernel.Tests -- pipeline   run the tests whose area or name contains "pipeline"
// Exit code: 0 all passed, 1 at least one failed, 2 the filter matched nothing.

var registry = new TestRegistry();

ContainerTests.Register(registry);
SecurityTests.Register(registry);
DependencyGraphTests.Register(registry);
TransactionEventTests.Register(registry);
PipelineTests.Register(registry);
BootTests.Register(registry);

var filter = args.Length == 0 ? null : string.Join(" ", args);

return await TestRunner.RunAsync(registry, filter, Console.Out);
