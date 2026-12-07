using AlfacodeTeam.ServicePlatform.Manifest;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;
using AlfacodeTeam.ServicePlatform.Security;
using AlfacodeTeam.ServicePlatform.Security.Contracts;
using KernelTests.Fixtures;
using KernelTests.Harness;

namespace KernelTests.Unit;

/// <summary>The action pipeline, end to end on a real in-process kernel.</summary>
public static class PipelineTests
{
    private const string Area = "Pipeline: dispatch, results and errors";

    public static void Register(TestRegistry r)
    {
        r.AddAsync(Area, "end to end: a module's action is dispatched and returns its payload", async () =>
        {
            var kernel = KernelFixture.Create(
                new ExecutionTrace(), new RecordingNotifier(), new[] { typeof(GreetingModule) }, Array.Empty<ApplicationAction>());

            var result = await kernel.Actions.DispatchAsync("greeting.hello", new GreetRequest("Ada"));

            Assert.True(result.IsSuccess, result.Error?.ToString());
            Assert.Equal<string?>("Hello, Ada", result.Value<string>());
        });

        r.AddAsync(Area, "an unknown action name returns NotFound with a machine code", async () =>
        {
            var kernel = KernelFixture.Create(
                new ExecutionTrace(), new RecordingNotifier(), new[] { typeof(GreetingModule) }, Array.Empty<ApplicationAction>());

            var result = await kernel.Actions.DispatchAsync("greeting.missing");

            Assert.Equal(ActionStatus.NotFound, result.Status);
            Assert.Equal("action.unknown", Assert.NotNull(result.Error).Code);
        });

        r.AddAsync(Area, "the correlation id is stamped on a FAILURE result as well as a success", async () =>
        {
            var kernel = KernelFixture.Create(
                new ExecutionTrace(), new RecordingNotifier(), new[] { typeof(GreetingModule) }, Array.Empty<ApplicationAction>());

            var failed = await kernel.Actions.DispatchAsync(ActionRequest.For("greeting.missing").WithCorrelationId("trace-42"));
            Assert.Equal("trace-42", Assert.NotNull(failed.Error).CorrelationId);

            var succeeded = await kernel.Actions.DispatchAsync(
                ActionRequest.For("greeting.hello", new GreetRequest("Ada")).WithCorrelationId("trace-43"));
            Assert.Equal<object?>("trace-43", succeeded.Meta["correlation_id"]);

            var generated = await kernel.Actions.DispatchAsync("greeting.missing");
            Assert.True(Assert.NotNull(generated.Error).CorrelationId.Length > 0, "a correlation id must be generated when none is supplied");
        });

        r.AddAsync(Area, "a DomainException becomes Invalid, not Failed", async () =>
        {
            var kernel = KernelFixture.Create(
                new ExecutionTrace(), new RecordingNotifier(), new[] { typeof(FaultModule) }, Array.Empty<ApplicationAction>());

            var result = await kernel.Actions.DispatchAsync("fault.domain");

            Assert.Equal(ActionStatus.Invalid, result.Status);
            Assert.Equal("Invoice is already paid.", Assert.NotNull(result.Error).Message);
        });

        r.AddAsync(Area, "a ValidationException carries its field errors into ActionError.Fields", async () =>
        {
            var kernel = KernelFixture.Create(
                new ExecutionTrace(), new RecordingNotifier(), new[] { typeof(FaultModule) }, Array.Empty<ApplicationAction>());

            var result = await kernel.Actions.DispatchAsync("fault.validation");

            Assert.Equal(ActionStatus.Invalid, result.Status);
            Assert.Equal("Email is required.", Assert.NotNull(result.Error).Fields["email"]);
        });

        r.AddAsync(Area, "an unknown exception becomes Failed, the public message does not leak it, and it is reported", async () =>
        {
            var notifier = new RecordingNotifier();
            var kernel = KernelFixture.Create(
                new ExecutionTrace(), notifier, new[] { typeof(FaultModule) }, Array.Empty<ApplicationAction>());

            var result = await kernel.Actions.DispatchAsync("fault.unknown");
            var error = Assert.NotNull(result.Error);

            Assert.Equal(ActionStatus.Failed, result.Status);
            Assert.Equal("Something went wrong. The details have been recorded.", error.Message);
            Assert.DoesNotContain(error.Message, "hunter2");
            Assert.Equal(1, notifier.Contexts.Count);
        });

        r.AddAsync(Area, "a security denial stops the action: no hook runs and the handler is never called", async () =>
        {
            var trace = new ExecutionTrace();
            var layer = new DelegateLayer(_ => new ValueTask<SecurityVerdict>(SecurityVerdict.DenyUnauthenticated()));
            var kernel = KernelFixture.Create(
                trace,
                new RecordingNotifier(),
                new[] { typeof(PipelineModule) },
                new[] { KernelFixture.App("app.ping", typeof(PingController), "Ping") },
                layers: new ISecurityLayer[] { layer });

            var result = await kernel.Actions.DispatchAsync("app.ping");

            Assert.Equal(ActionStatus.Unauthenticated, result.Status);
            Assert.Equal(0, trace.Entries.Count);
        });

        r.AddAsync(Area, "a security layer that throws does not leak its exception text to the user", async () =>
        {
            // REGRESSION TEST for a leak this suite found before anything ran.
            //
            // The gateway used to put the layer's exception message into the verdict
            // reason, and the security stage published that reason as the
            // user-facing error — so a layer that reads a credential store, a
            // certificate or a database put its host, path or connection string on
            // the user's screen, and into their support screenshot. Nothing logged
            // it either, so a layer crashing on every action looked like users
            // losing access for no reason.
            //
            // A broken layer is now an exception, which the error stage classifies
            // to a fixed sentence and reports to the notifiers. The payload below
            // is shaped like the thing that must never escape.
            var layer = new DelegateLayer(_ => throw new InvalidOperationException("credential store password=hunter2 unreachable"));
            var kernel = KernelFixture.Create(
                new ExecutionTrace(),
                new RecordingNotifier(),
                new[] { typeof(PipelineModule) },
                new[] { KernelFixture.App("app.ping", typeof(PingController), "Ping") },
                layers: new ISecurityLayer[] { layer });

            var result = await kernel.Actions.DispatchAsync("app.ping");

            Assert.True(result.IsFailure, "a layer that could not decide must not allow the action");
            Assert.DoesNotContain(Assert.NotNull(result.Error).Message, "hunter2");
        });

        r.AddAsync(Area, "hook slots run in priority order", async () =>
        {
            var trace = new ExecutionTrace();
            var kernel = KernelFixture.Create(
                trace,
                new RecordingNotifier(),
                new[] { typeof(PipelineModule) },
                new[] { KernelFixture.App("app.ping", typeof(PingController), "Ping") });

            await kernel.Actions.DispatchAsync("app.ping");

            // Registered as 60, 10, 30 in the module, and must run as 10, 30, 60.
            Assert.SequenceEqual(
                new[] { "hook:first", "hook:second", "hook:third" },
                trace.Entries.Where(entry => entry.StartsWith("hook:", StringComparison.Ordinal)));
        });

        r.AddAsync(Area, "an AfterExecute hook sees the handler's result", async () =>
        {
            var trace = new ExecutionTrace();
            var kernel = KernelFixture.Create(
                trace,
                new RecordingNotifier(),
                new[] { typeof(PipelineModule) },
                new[] { KernelFixture.App("app.ping", typeof(PingController), "Ping") });

            var result = await kernel.Actions.DispatchAsync("app.ping");

            Assert.Equal<string?>("pong", result.Value<string>());
            Assert.True(trace.Entries.Contains("observed:pong"), "the observer must read the handler's payload on the way out");
        });

        r.AddAsync(Area, "a filter that calls next TWICE runs the handler twice", async () =>
        {
            var trace = new ExecutionTrace();
            var kernel = KernelFixture.Create(
                trace,
                new RecordingNotifier(),
                new[] { typeof(PipelineModule) },
                new[] { KernelFixture.App("app.twice", typeof(PingController), "Ping", "twice") });

            var result = await kernel.Actions.DispatchAsync("app.twice");

            Assert.True(result.IsSuccess, result.Error?.ToString());
            Assert.Equal(2, trace.Entries.Count(entry => entry == "handler"));
        });

        r.AddAsync(Area, "filters run left to right and nest around the handler", async () =>
        {
            var trace = new ExecutionTrace();
            var kernel = KernelFixture.Create(
                trace,
                new RecordingNotifier(),
                new[] { typeof(PipelineModule) },
                new[] { KernelFixture.App("app.ping", typeof(PingController), "Ping", "trace.outer", "trace.inner") });

            await kernel.Actions.DispatchAsync("app.ping");

            var nested = trace.Entries
                .Where(entry => entry is "outer:in" or "inner:in" or "handler" or "inner:out" or "outer:out")
                .ToArray();
            Assert.SequenceEqual(new[] { "outer:in", "inner:in", "handler", "inner:out", "outer:out" }, nested);
        });
    }
}
