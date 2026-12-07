using System;
using System.Collections.Generic;

namespace AlfacodeTeam.ServicePlatform.Pipelines.Actions;

/// <summary>
/// The single result type every action returns — the desktop counterpart of the
/// PHP kernel's one <c>Response</c> class.
/// </summary>
/// <remarks>
/// <para>
/// ONE RESULT TYPE. The PHP kernel is emphatic that controllers are typed
/// <c>: Response</c> and that sibling response classes must never be
/// introduced, because a sibling is not <c>instanceof</c> the kernel type and
/// silently breaks the contract. The same rule holds here and C# makes it
/// cheaper to keep: <see cref="ActionResult"/> is <c>sealed</c>, so there is no
/// sibling to introduce.
/// </para>
/// <para>
/// IMMUTABLE. Every mutator (<see cref="WithMeta"/>,
/// <see cref="WithCorrelationId"/>) returns a new instance. A stage that
/// post-processes a result on the way out of the pipeline therefore cannot
/// disturb what an inner stage observed.
/// </para>
/// <para>
/// The payload is <c>object?</c> rather than a generic parameter. A generic
/// <c>ActionResult&lt;T&gt;</c> cannot flow through a pipeline whose stages are
/// declared once and know nothing about any action's return type: every stage
/// signature would need the same <c>T</c>, which would make a stage per type
/// instead of a pipeline. Read it back with <see cref="Value{T}"/>, which states
/// the expected type at the one place that knows it.
/// </para>
/// </remarks>
public sealed class ActionResult
{
    private static readonly IReadOnlyDictionary<string, object?> EmptyMeta =
        new Dictionary<string, object?>(0);

    private ActionResult(
        ActionStatus status,
        object? value,
        ActionError? error,
        IReadOnlyDictionary<string, object?> meta)
    {
        Status = status;
        Payload = value;
        Error = error;
        Meta = meta;
    }

    /// <summary>What happened.</summary>
    public ActionStatus Status { get; }

    /// <summary>
    /// The raw payload, or <c>null</c>. Prefer <see cref="Value{T}"/> /
    /// <see cref="TryGetValue{T}"/> over reading this directly.
    /// </summary>
    public object? Payload { get; }

    /// <summary>The error envelope on a failure, <c>null</c> on success.</summary>
    public ActionError? Error { get; }

    /// <summary>
    /// Out-of-band annotations a stage attached (timings, cache hits, the
    /// correlation id). Never business data — that belongs in <see cref="Payload"/>.
    /// </summary>
    public IReadOnlyDictionary<string, object?> Meta { get; }

    /// <summary>True for Ok / Created / NoContent.</summary>
    public bool IsSuccess => Status.IsSuccess();

    /// <summary>True for anything else.</summary>
    public bool IsFailure => Status.IsFailure();

    // ── Success factories ────────────────────────────────────────────────────

    /// <summary>Succeeded, with no payload.</summary>
    public static ActionResult Ok() => new(ActionStatus.Ok, null, null, EmptyMeta);

    /// <summary>Succeeded, carrying a payload.</summary>
    public static ActionResult Ok(object? value) => new(ActionStatus.Ok, value, null, EmptyMeta);

    /// <summary>Created something, carrying it (or its id).</summary>
    public static ActionResult Created(object? value) => new(ActionStatus.Created, value, null, EmptyMeta);

    /// <summary>Succeeded with nothing to return.</summary>
    public static ActionResult NoContent() => new(ActionStatus.NoContent, null, null, EmptyMeta);

    // ── Failure factories ────────────────────────────────────────────────────

    /// <summary>The target does not exist.</summary>
    public static ActionResult NotFound(string message = "The requested item was not found.", string code = "not_found") =>
        Failure(ActionStatus.NotFound, code, message);

    /// <summary>No authenticated identity. A UI should route to sign-in.</summary>
    public static ActionResult Unauthenticated(string message = "Authentication is required.", string code = "security.unauthenticated") =>
        Failure(ActionStatus.Unauthenticated, code, message);

    /// <summary>Authenticated but not permitted. A UI should say so, not route to sign-in.</summary>
    public static ActionResult Forbidden(string message = "You do not have permission to do that.", string code = "security.forbidden") =>
        Failure(ActionStatus.Forbidden, code, message);

    /// <summary>Input failed validation. <paramref name="fields"/> binds straight to a form.</summary>
    public static ActionResult Invalid(
        IReadOnlyDictionary<string, string> fields,
        string message = "Please correct the highlighted fields.",
        string code = "validation.failed")
    {
        ArgumentNullException.ThrowIfNull(fields);

        return new ActionResult(
            ActionStatus.Invalid,
            null,
            new ActionError { Code = code, Message = message, Fields = fields },
            EmptyMeta);
    }

    /// <summary>A single-field validation failure — the common case, spelled short.</summary>
    public static ActionResult Invalid(string field, string message) =>
        Invalid(new Dictionary<string, string>(1) { [field] = message });

    /// <summary>A concurrency or state conflict.</summary>
    public static ActionResult Conflict(string message = "That conflicts with the current state.", string code = "conflict") =>
        Failure(ActionStatus.Conflict, code, message);

    /// <summary>Rate limited, or a lock is held by someone else.</summary>
    public static ActionResult Throttled(string message = "Too many attempts. Try again shortly.", string code = "throttled") =>
        Failure(ActionStatus.Throttled, code, message);

    /// <summary>The caller cancelled, or a cancellation token fired.</summary>
    public static ActionResult Cancelled(string message = "The operation was cancelled.", string code = "cancelled") =>
        Failure(ActionStatus.Cancelled, code, message);

    /// <summary>An unexpected failure.</summary>
    public static ActionResult Failed(string message = "Something went wrong.", string code = "internal_error") =>
        Failure(ActionStatus.Failed, code, message);

    /// <summary>An external dependency failed.</summary>
    public static ActionResult Unavailable(string message = "A service this needs is unavailable.", string code = "unavailable") =>
        Failure(ActionStatus.Unavailable, code, message);

    /// <summary>Build any failure from its parts. The general form behind the named factories.</summary>
    public static ActionResult Failure(ActionStatus status, string code, string message, string layer = "")
    {
        if (status.IsSuccess())
        {
            throw new ArgumentOutOfRangeException(
                nameof(status),
                status,
                "ActionResult.Failure() was given a success status. Use Ok()/Created()/NoContent() instead — "
                + "a result that reports success while carrying an error envelope is the shape that makes a "
                + "failed operation look handled.");
        }

        return new ActionResult(
            status,
            null,
            new ActionError { Code = code, Message = message, Layer = layer },
            EmptyMeta);
    }

    /// <summary>Build a failure from an already-assembled envelope.</summary>
    public static ActionResult Failure(ActionStatus status, ActionError error)
    {
        ArgumentNullException.ThrowIfNull(error);

        return new ActionResult(status, null, error, EmptyMeta);
    }

    // ── Reading the payload ──────────────────────────────────────────────────

    /// <summary>
    /// The payload as <typeparamref name="T"/>.
    /// </summary>
    /// <exception cref="InvalidCastException">
    /// When the payload is present but is not a <typeparamref name="T"/>. This
    /// throws rather than returning <c>default</c> on purpose: a silent
    /// <c>null</c> here surfaces later as an empty screen with no failure
    /// anywhere to explain it.
    /// </exception>
    public T? Value<T>()
    {
        if (Payload is null)
        {
            return default;
        }

        if (Payload is T typed)
        {
            return typed;
        }

        throw new InvalidCastException(
            $"Action result payload is {Payload.GetType().FullName}, not {typeof(T).FullName}. "
            + "Check what the action actually returns.");
    }

    /// <summary>The payload as <typeparamref name="T"/>, or <c>false</c> if it is absent or another type.</summary>
    public bool TryGetValue<T>(out T? value)
    {
        if (Payload is T typed)
        {
            value = typed;
            return true;
        }

        value = default;
        return false;
    }

    // ── Immutable mutators ───────────────────────────────────────────────────

    /// <summary>This result with one more <see cref="Meta"/> entry. Returns a new instance.</summary>
    public ActionResult WithMeta(string key, object? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        var merged = new Dictionary<string, object?>(Meta.Count + 1);
        foreach (var pair in Meta)
        {
            merged[pair.Key] = pair.Value;
        }

        merged[key] = value;

        return new ActionResult(Status, Payload, Error, merged);
    }

    /// <summary>
    /// This result with the correlation id stamped on its error envelope and
    /// <see cref="Meta"/>. Applied by <see cref="Stages.CorrelationIdStage"/> on
    /// the way out, so every failure a user can see carries the id that finds it
    /// in the log.
    /// </summary>
    public ActionResult WithCorrelationId(string correlationId)
    {
        if (string.IsNullOrEmpty(correlationId))
        {
            return this;
        }

        var error = Error is null
            ? null
            : Error with { CorrelationId = correlationId };

        var merged = new Dictionary<string, object?>(Meta.Count + 1);
        foreach (var pair in Meta)
        {
            merged[pair.Key] = pair.Value;
        }

        merged["correlation_id"] = correlationId;

        return new ActionResult(Status, Payload, error, merged);
    }

    public override string ToString() =>
        Error is null ? $"{Status}" : $"{Status} ({Error})";
}
