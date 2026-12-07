using AlfacodeTeam.ServicePlatform.Pipelines.Actions;

namespace KernelTests.Fixtures;

// Stages record into the trace so a test can assert order without reflection.
// Each is resolved from the core container, so each takes only ports.

public sealed class HookFirst : IActionStage
{
    private readonly IExecutionTrace _trace;

    public HookFirst(IExecutionTrace trace) => _trace = trace;

    public ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next)
    {
        _trace.Record("hook:first");
        return next(request);
    }
}

public sealed class HookSecond : IActionStage
{
    private readonly IExecutionTrace _trace;

    public HookSecond(IExecutionTrace trace) => _trace = trace;

    public ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next)
    {
        _trace.Record("hook:second");
        return next(request);
    }
}

public sealed class HookThird : IActionStage
{
    private readonly IExecutionTrace _trace;

    public HookThird(IExecutionTrace trace) => _trace = trace;

    public ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next)
    {
        _trace.Record("hook:third");
        return next(request);
    }
}

/// <summary>AfterExecute observer: it calls next and reads the handler's result on the way back out.</summary>
public sealed class ResultObserver : IActionStage
{
    private readonly IExecutionTrace _trace;

    public ResultObserver(IExecutionTrace trace) => _trace = trace;

    public async ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next)
    {
        var result = await next(request).ConfigureAwait(false);
        _trace.Record("observed:" + result.Payload);
        return result;
    }
}

public sealed class OuterFilter : IActionStage
{
    private readonly IExecutionTrace _trace;

    public OuterFilter(IExecutionTrace trace) => _trace = trace;

    public async ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next)
    {
        _trace.Record("outer:in");
        var result = await next(request).ConfigureAwait(false);
        _trace.Record("outer:out");
        return result;
    }
}

public sealed class InnerFilter : IActionStage
{
    private readonly IExecutionTrace _trace;

    public InnerFilter(IExecutionTrace trace) => _trace = trace;

    public async ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next)
    {
        _trace.Record("inner:in");
        var result = await next(request).ConfigureAwait(false);
        _trace.Record("inner:out");
        return result;
    }
}

/// <summary>Calls next twice. A shared cursor in the pipeline would make the second call start from the wrong stage.</summary>
public sealed class TwiceFilter : IActionStage
{
    private readonly IExecutionTrace _trace;

    public TwiceFilter(IExecutionTrace trace) => _trace = trace;

    public async ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next)
    {
        _trace.Record("twice:first");
        await next(request).ConfigureAwait(false);
        return await next(request).ConfigureAwait(false);
    }
}
