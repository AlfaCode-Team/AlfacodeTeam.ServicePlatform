using System;
using System.Threading;
using System.Threading.Tasks;

namespace AlfacodeTeam.ServicePlatform.Ports;

/// <summary>A job taken off a queue, with the bookkeeping needed to resolve it.</summary>
public sealed record QueuedJob
{
    /// <summary>The queue's own id for this message. Needed to ack, release or fail it.</summary>
    public required string JobId { get; init; }

    /// <summary>The job name, which a worker maps to a handler.</summary>
    public required string JobName { get; init; }

    /// <summary>The job's input, as stored.</summary>
    public string Payload { get; init; } = string.Empty;

    /// <summary>Which queue it came from.</summary>
    public string Queue { get; init; } = "default";

    /// <summary>
    /// How many times delivery has been attempted, INCLUDING this one. Starts at 1.
    /// </summary>
    public int Attempts { get; init; } = 1;

    /// <summary>When it was first enqueued.</summary>
    public DateTimeOffset EnqueuedAt { get; init; }
}

/// <summary>
/// Deferred work: something that should happen, but not while the user waits.
/// </summary>
/// <remarks>
/// <para>
/// WHY A DESKTOP APPLICATION NEEDS ONE. Not for scale — for durability and for
/// responsiveness. A sync that must survive the application being closed
/// mid-way, a batch of 400 PDFs that must not freeze the window, a retry of an
/// upload that failed because the laptop was on a train: all of them are the same
/// shape, and all of them need the work to be recorded somewhere that outlives the
/// current click.
/// </para>
/// <para>
/// THE QUEUE IS AN INPUT CHANNEL. Whoever can write to it is calling into the
/// application. On the desktop the queue is usually a local file or table that the
/// user can edit, so a worker must treat a dequeued payload as untrusted input and
/// validate it exactly as it would validate a form — never as something the
/// application itself wrote and can therefore trust.
/// </para>
/// <para>
/// ACK, RELEASE OR FAIL — ALWAYS EXACTLY ONE. A job that is neither acked nor
/// released stays invisible until its lease expires and then runs again, which is
/// how one email gets sent four times. Resolve every dequeued job on every path,
/// including the exception path.
/// </para>
/// <para>
/// A REJECTED JOB GOES TO <see cref="FailAsync"/>, NOT <see cref="AckAsync"/>.
/// Acking deletes the only evidence that something wrote a payload the application
/// would not accept.
/// </para>
/// </remarks>
public interface IQueuePort
{
    /// <summary>Enqueue work. Returns the queue's id for it.</summary>
    Task<string> PushAsync(
        string jobName,
        object? payload = null,
        string queue = "default",
        TimeSpan delay = default,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Take the next available job, or <c>null</c> when the queue is empty.
    /// </summary>
    /// <param name="lease">
    /// How long this consumer has to resolve the job before the queue offers it to
    /// someone else. Long enough for the slowest legitimate run, or a long job
    /// gets a second worker partway through.
    /// </param>
    Task<QueuedJob?> PopAsync(
        string queue = "default",
        TimeSpan lease = default,
        CancellationToken cancellationToken = default);

    /// <summary>Done. Remove it for good.</summary>
    Task AckAsync(QueuedJob job, CancellationToken cancellationToken = default);

    /// <summary>Not done; try again later. Used for a retryable failure.</summary>
    Task ReleaseAsync(QueuedJob job, TimeSpan delay = default, CancellationToken cancellationToken = default);

    /// <summary>Permanently failed. Move it to the dead-letter store, keeping the payload.</summary>
    Task FailAsync(QueuedJob job, Exception? reason = null, CancellationToken cancellationToken = default);

    /// <summary>How many jobs are waiting.</summary>
    Task<int> SizeAsync(string queue = "default", CancellationToken cancellationToken = default);
}
