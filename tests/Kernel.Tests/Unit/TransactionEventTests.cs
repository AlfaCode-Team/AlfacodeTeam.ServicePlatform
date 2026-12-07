using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Database;
using AlfacodeTeam.ServicePlatform.Events;
using AlfacodeTeam.ServicePlatform.Events.Contracts;
using AlfacodeTeam.ServicePlatform.Exceptions;
using KernelTests.Fixtures;
using KernelTests.Harness;

namespace KernelTests.Unit;

/// <summary>Nested transactions, the domain-event collector, and the integration event bus.</summary>
public static class TransactionEventTests
{
    private const string Area = "Transactions and events";

    public static void Register(TestRegistry r)
    {
        r.AddAsync(Area, "nested BeginAsync commits only at the outermost CommitAsync", async () =>
        {
            var database = new FakeDatabase();
            var transactions = new TransactionManager(database);

            await transactions.BeginAsync();
            await transactions.BeginAsync();
            Assert.Equal(2, transactions.Depth);

            await transactions.CommitAsync();
            Assert.Equal(0, database.Commits);
            Assert.True(transactions.InTransaction);

            await transactions.CommitAsync();
            Assert.Equal(1, database.Begins);
            Assert.Equal(1, database.Commits);
        });

        r.AddAsync(Area, "RollbackAsync unwinds the whole nesting, and is a no-op when nothing is open", async () =>
        {
            var database = new FakeDatabase();
            var transactions = new TransactionManager(database);

            await transactions.BeginAsync();
            await transactions.BeginAsync();
            await transactions.BeginAsync();
            await transactions.RollbackAsync();

            Assert.Equal(0, transactions.Depth);
            Assert.Equal(1, database.Rollbacks);
            Assert.False(database.InTransaction);

            var idle = new FakeDatabase();
            await new TransactionManager(idle).RollbackAsync();
            Assert.Equal(0, idle.Rollbacks);
        });

        r.AddAsync(Area, "CommitAsync with nothing open throws InvalidOperationException", async () =>
        {
            // CommitAsync is async, so the fault lives in the returned task: ThrowsAsync, not Throws.
            var transactions = new TransactionManager(new FakeDatabase());

            await Assert.ThrowsAsync<InvalidOperationException>(() => transactions.CommitAsync());
        });

        r.Add(Area, "DomainEventCollector: Collect outside a collection throws", () =>
        {
            var collector = new DomainEventCollector();

            Assert.Throws<InvalidOperationException>(() => collector.Collect(new FakeDomainEvent()));
        });

        r.Add(Area, "DomainEventCollector: Release returns the events and clears; Discard empties", () =>
        {
            var collector = new DomainEventCollector();

            collector.BeginCollection();
            collector.Collect(new FakeDomainEvent());
            collector.Collect(new FakeDomainEvent());

            var released = collector.Release();
            Assert.Equal(2, released.Count);
            Assert.Equal(0, collector.Count);
            Assert.False(collector.IsCollecting);

            collector.BeginCollection();
            collector.Collect(new FakeDomainEvent());
            collector.Discard();
            Assert.Equal(0, collector.Count);
            Assert.False(collector.IsCollecting);
        });

        r.AddAsync(Area, "EventBus.DispatchAsync returns failures and isolates a throwing listener from the rest", async () =>
        {
            var log = new ListenerLog();
            var container = new ModuleContainer(new CoreContainer());
            container.Instance<ListenerLog>(log);

            var bus = new EventBus(container);
            bus.Subscribe("invoice.created", typeof(ThrowingListener));
            bus.Subscribe("invoice.created", typeof(RecordingListener));

            var failures = await bus.DispatchAsync(new InvoiceCreated());

            Assert.Equal(1, failures.Count);
            Assert.True(failures.ContainsKey(typeof(ThrowingListener)), "the failing listener must be reported");
            Assert.SequenceEqual(new[] { "handled:invoice.created" }, log.Items,
                "the listener after the failing one must still run");
        });

        r.AddAsync(Area, "EventBus surfaces ScopeViolationException for a listener internal to another module", async () =>
        {
            // The listener has a parameterless constructor, so a fallback to Activator would
            // silently run it. The scope failure must surface instead.
            var container = new ModuleContainer(new CoreContainer());
            container.SetScope("billing");
            container.BindInternal(typeof(BillingOnlyListener), _ => new BillingOnlyListener());

            var bus = new EventBus(container);
            bus.Subscribe("invoice.created", typeof(BillingOnlyListener));

            var failures = await bus.DispatchAsync(new InvoiceCreated());

            Assert.True(failures.TryGetValue(typeof(BillingOnlyListener), out var failure), "the listener must be reported as failed");
            Assert.True(failure is ScopeViolationException, $"expected ScopeViolationException but was {failure?.GetType().Name}");
        });

        r.AddAsync(Area, "EventBus does not run a listener whose dependency is unbound, even if it has a parameterless constructor", async () =>
        {
            // REGRESSION TEST for a silent-wrong-behaviour bug this suite found
            // before anything ran.
            //
            // The bus used to fall back to Activator.CreateInstance whenever the
            // container refused and the listener had any parameterless
            // constructor. So a listener with both constructors, whose dependency
            // was unbound, got built WITHOUT it: the event was handled, nothing
            // threw, nothing was logged, and the handler quietly did half its job.
            //
            // The fallback is gone. It existed only to work around a limitation of
            // the PHP container that this one does not have — this container
            // autowires an unbound concrete class — so it could never rescue a
            // working listener, only mask a real refusal.
            var bus = new EventBus(new ModuleContainer(new CoreContainer()));
            bus.Subscribe("invoice.created", typeof(ListenerWithUnboundPort));

            var failures = await bus.DispatchAsync(new InvoiceCreated());

            Assert.True(failures.ContainsKey(typeof(ListenerWithUnboundPort)),
                "an unresolvable dependency must be reported, not replaced by new()");
        });
    }
}

/// <summary>Has a parameterless constructor and one that needs an unbound port. The port must still fail it.</summary>
public sealed class ListenerWithUnboundPort : IEventListener
{
    public ListenerWithUnboundPort()
    {
    }

    public ListenerWithUnboundPort(IMissingPort port)
    {
    }

    public Task HandleAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}
