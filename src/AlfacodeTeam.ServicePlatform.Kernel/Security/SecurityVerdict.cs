using System;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;

namespace AlfacodeTeam.ServicePlatform.Security;

/// <summary>
/// What a security layer decided: let it through, let it through with an identity,
/// or stop it.
/// </summary>
/// <remarks>
/// <para>
/// A VERDICT, NOT AN EXCEPTION. Security layers RETURN this and never throw. The
/// PHP kernel is emphatic about it and the reason is worth restating: a layer that
/// throws makes "denied" and "the layer itself is broken" the same event, so a bug
/// in a security check becomes an outage rather than a logged refusal — and the
/// catch block that handles both ends up deciding policy.
/// </para>
/// <para>
/// A denial carries a reason for the LOG and a status for the UI. It does not
/// carry which layer or which rule refused: that detail goes to the log, so a
/// probing caller learns only that they were refused.
/// </para>
/// </remarks>
public sealed class SecurityVerdict
{
    private SecurityVerdict(bool allowed, ActionStatus status, string code, string reason, Identity? identity)
    {
        IsAllowed = allowed;
        Status = status;
        Code = code;
        Reason = reason;
        Identity = identity;
    }

    /// <summary>The action may proceed.</summary>
    public bool IsAllowed { get; }

    /// <summary>The action was refused.</summary>
    public bool IsDenied => !IsAllowed;

    /// <summary>The outcome to report on a denial. Meaningless when allowed.</summary>
    public ActionStatus Status { get; }

    /// <summary>The machine code for the error envelope on a denial.</summary>
    public string Code { get; }

    /// <summary>Why it was refused. Shown to the user and written to the log.</summary>
    public string Reason { get; }

    /// <summary>
    /// The identity this layer resolved, or <c>null</c> if it resolved none.
    /// Attached to the request so LATER layers — and every module — can see it.
    /// </summary>
    public Identity? Identity { get; }

    /// <summary>Proceed, changing nothing.</summary>
    public static SecurityVerdict Allow() =>
        new(allowed: true, ActionStatus.Ok, string.Empty, string.Empty, identity: null);

    /// <summary>Proceed, carrying the identity this layer resolved.</summary>
    public static SecurityVerdict AllowWith(Identity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return new SecurityVerdict(allowed: true, ActionStatus.Ok, string.Empty, string.Empty, identity);
    }

    /// <summary>
    /// Refuse. Nothing after this layer runs, and no module is ever loaded.
    /// </summary>
    /// <param name="reason">Why. Written to the log and shown to the user.</param>
    /// <param name="status">
    /// <see cref="ActionStatus.Unauthenticated"/> when there is no identity and
    /// signing in would help; <see cref="ActionStatus.Forbidden"/> when there is
    /// one and it is not enough. A UI routes those differently, and sending a
    /// signed-in user to the sign-in screen is the bug that distinction prevents.
    /// </param>
    /// <param name="code">Machine code for the envelope.</param>
    public static SecurityVerdict Deny(
        string reason,
        ActionStatus status = ActionStatus.Forbidden,
        string code = "security.denied")
    {
        if (status.IsSuccess())
        {
            throw new ArgumentOutOfRangeException(
                nameof(status),
                status,
                "A denial cannot carry a success status — the pipeline would refuse the action and then "
                + "report that it worked.");
        }

        return new SecurityVerdict(allowed: false, status, code, reason, identity: null);
    }

    /// <summary>Refuse because nobody is signed in. A UI should route to sign-in.</summary>
    public static SecurityVerdict DenyUnauthenticated(string reason = "You need to sign in to do that.") =>
        Deny(reason, ActionStatus.Unauthenticated, "security.unauthenticated");

    public override string ToString() =>
        IsAllowed ? $"Allow({Identity?.ToString() ?? "no identity"})" : $"Deny({Status}, {Reason})";
}
