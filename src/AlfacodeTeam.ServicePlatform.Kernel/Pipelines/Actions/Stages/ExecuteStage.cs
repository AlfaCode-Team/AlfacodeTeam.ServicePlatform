using System;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Manifest;

namespace AlfacodeTeam.ServicePlatform.Pipelines.Actions.Stages;

/// <summary>
/// Builds the controller and calls the handler. Terminal — it never calls
/// <c>next</c>.
/// </summary>
/// <remarks>
/// <para>
/// THE CONTROLLER IS RESOLVED IN ITS MODULE'S SCOPE, which is the one place the
/// kernel deliberately enters a module's scope from outside. The scope comes from
/// the COMPILED ACTION, not from anything a caller can influence, so a controller
/// reaches its own module's internal bindings and no other module's.
/// </para>
/// <para>
/// IT IS TERMINAL, AND THAT IS WHY "AFTER EXECUTE" HOOKS SIT IN FRONT OF IT. The
/// PHP kernel has the comment recording the mistake: a stage registered AFTER a
/// terminal stage was never reached at all, so an entire hook slot silently did
/// nothing. Placed before it, each hook calls <c>next</c> and receives the
/// handler's result on the way back out — which is what "after execute" means in
/// an onion.
/// </para>
/// <para>
/// Everything reflective was prepared at boot: the method, its return shape and
/// what to pass for each parameter. What happens here is an array fill and an
/// <see cref="MethodBase.Invoke(object, object[])"/>.
/// </para>
/// </remarks>
public sealed class ExecuteStage : IActionStage
{
    /// <inheritdoc />
    public async ValueTask<ActionResult> HandleAsync(ActionRequest request, ActionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(request);

        var descriptor = request.RequireDescriptor();
        var container = request.RequireContainer();

        var controller = container.MakeInScope(descriptor.ControllerType, descriptor.Solves);
        var arguments = BindArguments(descriptor, request);

        object? returned;
        try
        {
            // MethodInvoker, prepared at boot: see CompiledAction.Invoker. It
            // propagates the handler's exception DIRECTLY, so a DomainException
            // arrives as itself and the error stage classifies it correctly without
            // anything here having to unwrap.
            returned = descriptor.Invoker.Invoke(controller, arguments);
        }
        catch (TargetInvocationException wrapper) when (wrapper.InnerException is not null)
        {
            // Kept as a belt: a handler that itself invokes something reflectively
            // can still surface a wrapper, and the error stage classifies by TYPE —
            // so a DomainException arriving wrapped would be reported as an unknown
            // critical failure, alerting somebody at 2am about a mistyped invoice.
            ExceptionDispatchInfo.Capture(wrapper.InnerException).Throw();
            throw; // unreachable; satisfies the compiler's flow analysis
        }

        // Checked BEFORE the cast. A non-async method declared to return
        // Task<ActionResult> may legally return null, and casting null to a Task
        // succeeds — so the failure would surface as a NullReferenceException
        // from inside the await, naming nothing useful.
        if (returned is null)
        {
            throw NullResult(descriptor);
        }

        ActionResult? result;

        switch (descriptor.ReturnKind)
        {
            case HandlerReturnKind.Synchronous:
                result = (ActionResult)returned;
                break;

            case HandlerReturnKind.Task:
                result = await ((Task<ActionResult>)returned).ConfigureAwait(false);
                break;

            case HandlerReturnKind.ValueTask:
                result = await ((ValueTask<ActionResult>)returned).ConfigureAwait(false);
                break;

            default:
                throw new InvalidOperationException(
                    $"Action [{descriptor.Name}] has an unsupported return kind {descriptor.ReturnKind}.");
        }

        // And checked again AFTER the await: an async handler can complete with a
        // null result, which the check above cannot see.
        return result ?? throw NullResult(descriptor);
    }

    private static InvalidOperationException NullResult(CompiledAction descriptor) =>
        new($"The handler for action [{descriptor.Name}] "
            + $"({descriptor.ControllerType.Name}.{descriptor.Method.Name}) returned null. "
            + "Return ActionResult.Ok(), ActionResult.NoContent(), or a failure — never null. A null "
            + "result cannot be rendered and cannot be told apart from a handler that did nothing.");

    /// <summary>
    /// Fill the argument array from the bindings classified at boot.
    /// </summary>
    private static object?[] BindArguments(CompiledAction descriptor, ActionRequest request)
    {
        if (descriptor.Parameters.Count == 0)
        {
            return Array.Empty<object?>();
        }

        var arguments = new object?[descriptor.Parameters.Count];

        for (var i = 0; i < descriptor.Parameters.Count; i++)
        {
            var parameter = descriptor.Parameters[i];

            arguments[i] = parameter.Kind switch
            {
                HandlerParameterKind.Request => request,
                HandlerParameterKind.CancellationToken => request.CancellationToken,
                HandlerParameterKind.Identity => request.Identity,
                HandlerParameterKind.Payload => BindPayload(parameter, descriptor, request),
                _ => throw new InvalidOperationException(
                    $"Unhandled parameter kind {parameter.Kind} on action [{descriptor.Name}]."),
            };
        }

        return arguments;
    }

    private static object? BindPayload(
        HandlerParameter parameter,
        CompiledAction descriptor,
        ActionRequest request)
    {
        var payload = request.Payload;

        if (payload is null)
        {
            if (parameter.IsOptional || !parameter.ParameterType.IsValueType)
            {
                // A reference-typed parameter accepts null. Whether the handler
                // TOLERATES null is the handler's business — guarding it here
                // would mean the kernel deciding that every payload is mandatory,
                // which is wrong for a list or a refresh action that takes none.
                return null;
            }

            throw new InvalidOperationException(
                $"Action [{descriptor.Name}] was dispatched with no payload, but "
                + $"{descriptor.ControllerType.Name}.{descriptor.Method.Name} declares a required "
                + $"{parameter.ParameterType.Name} parameter '{parameter.Name}'.\n"
                + $"Dispatch it as: DispatchAsync(\"{descriptor.Name}\", new {parameter.ParameterType.Name}(...)).");
        }

        if (parameter.ParameterType.IsInstanceOfType(payload))
        {
            return payload;
        }

        throw new InvalidOperationException(
            $"Action [{descriptor.Name}] was dispatched with a {payload.GetType().Name} payload, but "
            + $"{descriptor.ControllerType.Name}.{descriptor.Method.Name} expects "
            + $"{parameter.ParameterType.Name}.");
    }
}
