using AlfacodeTeam.ServicePlatform.Manifest;
using AlfacodeTeam.ServicePlatform;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;
using KernelTests.Fixtures;
using KernelTests.Harness;

namespace KernelTests.Unit;

/// <summary>
/// What the boot pipeline refuses. Every case here must fail at Build() (or at first
/// materialize, for the seal-time check), with the offending name in the message.
/// Settings come from TestSettings, never the process environment.
/// </summary>
public static class BootTests
{
    private const string Area = "Boot: refusals and configuration";

    public static void Register(TestRegistry r)
    {
        r.Add(Area, "two modules claiming the same solves domain fail the boot", () =>
        {
            var error = Assert.Throws<BootFailureException>(() =>
                KernelFixture.Configure(
                    new ExecutionTrace(),
                    new RecordingNotifier(),
                    new[] { typeof(GreetingModule), typeof(GreetingDuplicateModule) },
                    Array.Empty<ApplicationAction>()).Build());

            Assert.Contains(error.Message, "greeting.core");
        });

        r.Add(Area, "IModule.Requires disagreeing with module.json fails the boot (drift)", () =>
        {
            var error = Assert.Throws<BootFailureException>(() =>
                KernelFixture.Configure(
                    new ExecutionTrace(),
                    new RecordingNotifier(),
                    new[] { typeof(DriftModule) },
                    Array.Empty<ApplicationAction>()).Build());

            Assert.Contains(error.Message, "greeting.core");
        });

        r.Add(Area, "a required setting with no default fails the boot, naming the key", () =>
        {
            var error = Assert.Throws<BootFailureException>(() =>
                KernelFixture.Configure(
                    new ExecutionTrace(),
                    new RecordingNotifier(),
                    new[] { typeof(ConfigModule) },
                    Array.Empty<ApplicationAction>(),
                    settings: TestSettings.Of()).Build());

            Assert.Contains(error.Message, "KERNEL_TEST_REQUIRED");
        });

        r.Add(Area, "a setting with a default boots, and the default is what the application reads", () =>
        {
            var kernel = KernelFixture.Create(
                new ExecutionTrace(),
                new RecordingNotifier(),
                new[] { typeof(ConfigModule) },
                Array.Empty<ApplicationAction>(),
                settings: TestSettings.Of("KERNEL_TEST_REQUIRED", "present"));

            Assert.Equal("present", kernel.Config.Get("KERNEL_TEST_REQUIRED"));
            Assert.Equal("fallback", kernel.Config.Get("KERNEL_TEST_DEFAULTED"));
        });

        r.Add(Area, "an unknown requires[] domain fails the boot", () =>
        {
            var error = Assert.Throws<BootFailureException>(() =>
                KernelFixture.Configure(
                    new ExecutionTrace(),
                    new RecordingNotifier(),
                    new[] { typeof(OrphanModule) },
                    Array.Empty<ApplicationAction>()).Build());

            Assert.Contains(error.Message, "nothing.solves.this");
        });

        r.Add(Area, "a handler method that does not exist fails the boot", () =>
        {
            var error = Assert.Throws<BootFailureException>(() =>
                KernelFixture.Configure(
                    new ExecutionTrace(),
                    new RecordingNotifier(),
                    new[] { typeof(BrokenHandlerModule) },
                    Array.Empty<ApplicationAction>()).Build());

            Assert.Contains(error.Message, "DoesNotExist");
        });

        r.Add(Area, "a handler returning void fails the boot", () =>
        {
            var error = Assert.Throws<BootFailureException>(() =>
                KernelFixture.Configure(
                    new ExecutionTrace(),
                    new RecordingNotifier(),
                    new[] { typeof(BadReturnModule) },
                    Array.Empty<ApplicationAction>()).Build());

            Assert.Contains(error.Message, "BadReturnController.Run");
        });

        r.Add(Area, "a disable entry matching nothing fails the boot", () =>
        {
            var error = Assert.Throws<BootFailureException>(() =>
                KernelFixture.Configure(
                    new ExecutionTrace(),
                    new RecordingNotifier(),
                    new[] { typeof(GreetingModule) },
                    Array.Empty<ApplicationAction>())
                    .WithDisabledActions("no.such.action")
                    .Build());

            Assert.Contains(error.Message, "no.such.action");
        });

        r.AddAsync(Area, "a disable entry naming a real action removes it from dispatch", async () =>
        {
            var kernel = KernelFixture.Configure(
                new ExecutionTrace(),
                new RecordingNotifier(),
                new[] { typeof(GreetingModule) },
                Array.Empty<ApplicationAction>())
                .WithDisabledActions("greeting.hello")
                .Build();

            var result = await kernel.Actions.DispatchAsync("greeting.hello", new GreetRequest("Ada"));

            Assert.Equal(ActionStatus.NotFound, result.Status);
        });

        r.Add(Area, "a filter alias no module registered fails at seal, naming the action", () =>
        {
            // Build() succeeds: the alias check runs when the pipeline is sealed, which is
            // the first materialize (the first use of Actions).
            var kernel = KernelFixture.Configure(
                new ExecutionTrace(),
                new RecordingNotifier(),
                Array.Empty<Type>(),
                new[] { KernelFixture.App("app.ghost", typeof(PingController), "Ping", "ghost.alias") })
                .Build();

            var error = Assert.Throws<BootFailureException>(() =>
            {
                _ = kernel.Actions;
            });

            Assert.Contains(error.Message, "ghost.alias");
        });
    }
}
