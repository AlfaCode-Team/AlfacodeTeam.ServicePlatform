using KernelTests.Harness;
using ServerTests.Unit;

// Usage:
//   dotnet run --project tests/Server.Tests            run every test
//   dotnet run --project tests/Server.Tests -- http     run the ones matching "http"
// Exit code: 0 all passed, 1 at least one failed, 2 the filter matched nothing.

var registry = new TestRegistry();

HttpProtocolTests.Register(registry);
RoutingAndTemplateTests.Register(registry);
StaticCompressionJsonTests.Register(registry);
WebSocketProtocolTests.Register(registry);
TlsTests.Register(registry);
HttpsRedirectTests.Register(registry);
ServiceHostTests.Register(registry);

var filter = args.Length == 0 ? null : string.Join(" ", args);

return await TestRunner.RunAsync(registry, filter, Console.Out);
