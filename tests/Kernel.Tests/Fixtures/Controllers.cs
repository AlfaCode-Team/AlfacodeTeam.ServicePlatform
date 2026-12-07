using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;

namespace KernelTests.Fixtures;

public sealed record GreetRequest(string Name);

public interface IGreetingService
{
    string Greet(string name);
}

/// <summary>Internal to the greeting module. Only the module's own scope may resolve it.</summary>
public interface IGreetingRepository
{
    string Prefix { get; }
}

public sealed class GreetingRepository : IGreetingRepository
{
    public string Prefix => "Hello";
}

public sealed class GreetingService : IGreetingService
{
    private readonly IGreetingRepository _repository;

    public GreetingService(IGreetingRepository repository)
    {
        _repository = repository;
    }

    public string Greet(string name) => _repository.Prefix + ", " + name;
}

/// <summary>Handler for the greeting module. Its payload is <see cref="GreetRequest"/>.</summary>
public sealed class GreetingController
{
    private readonly IGreetingService _greetings;

    public GreetingController(IGreetingService greetings)
    {
        _greetings = greetings;
    }

    public ActionResult Hello(GreetRequest request) => ActionResult.Ok(_greetings.Greet(request.Name));
}

/// <summary>Handler that throws each kind of failure the error classifier must map.</summary>
public sealed class FaultController
{
    public ActionResult Domain() => throw new DomainException("Invoice is already paid.");

    public ActionResult Validation() => throw ValidationException.ForField("email", "Email is required.");

    public ActionResult Unknown() =>
        throw new InvalidOperationException("password=hunter2 was rejected by the database");
}

/// <summary>Handler whose method returns void. The boot must reject it.</summary>
public sealed class BadReturnController
{
    public void Run()
    {
    }
}

/// <summary>Handler for the pipeline tests. Records that it ran, and what it returned.</summary>
public sealed class PingController
{
    private readonly IExecutionTrace _trace;

    public PingController(IExecutionTrace trace)
    {
        _trace = trace;
    }

    public ActionResult Ping()
    {
        _trace.Record("handler");
        return ActionResult.Ok("pong");
    }
}
