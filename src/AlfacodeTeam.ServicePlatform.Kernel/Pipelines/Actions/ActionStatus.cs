namespace AlfacodeTeam.ServicePlatform.Pipelines.Actions;

/// <summary>
/// The outcome of an action, and the kernel's replacement for an HTTP status code.
/// </summary>
/// <remarks>
/// <para>
/// The PHP kernel types every controller as <c>: Response</c> and leans on HTTP
/// status codes to say what happened. A desktop application has no HTTP, and
/// handing a window a <c>422</c> teaches every view layer a protocol it has no
/// reason to know. So the kernel names the outcomes instead, and a UI binds on
/// the name.
/// </para>
/// <para>
/// The numeric codes are kept — see <see cref="ActionStatusExtensions.ToHttpStatus"/> —
/// for exactly two purposes: log and telemetry parity with the PHP kernel, and
/// the day an action is also exposed over HTTP by a companion service. Nothing
/// in the pipeline branches on the number.
/// </para>
/// </remarks>
public enum ActionStatus
{
    /// <summary>Succeeded. The result may carry a value.</summary>
    Ok = 0,

    /// <summary>Succeeded and created something. The result carries the new entity or its id.</summary>
    Created = 1,

    /// <summary>Succeeded with nothing to return.</summary>
    NoContent = 2,

    /// <summary>The caller is not authenticated. A UI should route to sign-in.</summary>
    Unauthenticated = 10,

    /// <summary>The caller is authenticated but not permitted. A UI should say so, not route to sign-in.</summary>
    Forbidden = 11,

    /// <summary>The target does not exist.</summary>
    NotFound = 12,

    /// <summary>
    /// The input failed validation. <see cref="ActionError.Fields"/> carries
    /// field-level messages a form can bind directly.
    /// </summary>
    Invalid = 13,

    /// <summary>A concurrency or state conflict — an optimistic-lock failure, a duplicate.</summary>
    Conflict = 14,

    /// <summary>The caller is being rate limited or a lock is held.</summary>
    Throttled = 15,

    /// <summary>The caller cancelled, or a <see cref="System.Threading.CancellationToken"/> fired.</summary>
    Cancelled = 16,

    /// <summary>An unexpected failure. The error envelope carries a correlation id, never a stack trace.</summary>
    Failed = 50,

    /// <summary>An external system the application depends on failed.</summary>
    Unavailable = 51,
}

/// <summary>Helpers over <see cref="ActionStatus"/>.</summary>
public static class ActionStatusExtensions
{
    /// <summary>True for <see cref="ActionStatus.Ok"/>, <see cref="ActionStatus.Created"/> and <see cref="ActionStatus.NoContent"/>.</summary>
    public static bool IsSuccess(this ActionStatus status) =>
        status is ActionStatus.Ok or ActionStatus.Created or ActionStatus.NoContent;

    /// <summary>True for anything that is not a success.</summary>
    public static bool IsFailure(this ActionStatus status) => !status.IsSuccess();

    /// <summary>
    /// The HTTP status this outcome corresponds to, for log parity with the PHP
    /// kernel and for a companion HTTP surface. The pipeline never reads it.
    /// </summary>
    public static int ToHttpStatus(this ActionStatus status) => status switch
    {
        ActionStatus.Ok              => 200,
        ActionStatus.Created         => 201,
        ActionStatus.NoContent       => 204,
        ActionStatus.Unauthenticated => 401,
        ActionStatus.Forbidden       => 403,
        ActionStatus.NotFound        => 404,
        ActionStatus.Invalid         => 422,
        ActionStatus.Conflict        => 409,
        ActionStatus.Throttled       => 429,
        ActionStatus.Cancelled       => 499,
        ActionStatus.Failed          => 500,
        ActionStatus.Unavailable     => 502,
        _                            => 500,
    };
}
