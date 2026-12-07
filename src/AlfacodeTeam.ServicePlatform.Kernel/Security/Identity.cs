using System;
using System.Collections.Generic;
using System.Linq;

namespace AlfacodeTeam.ServicePlatform.Security;

/// <summary>
/// How the caller proved who they are.
/// </summary>
/// <remarks>
/// The PHP kernel calls this <c>tokenType</c> and its values are <c>jwt</c>,
/// <c>api_key</c>, <c>session</c> — all of them things that arrive over a wire. A
/// desktop application authenticates differently, so the names are different, but
/// the purpose is identical: an audit trail that records HOW someone was
/// authenticated, and a service that can refuse an operation to a weaker
/// credential than it requires.
/// </remarks>
public enum CredentialKind
{
    /// <summary>Nobody is signed in.</summary>
    None = 0,

    /// <summary>The signed-in Windows/OS account, trusted as-is.</summary>
    OperatingSystem = 1,

    /// <summary>Username and password verified against the application's own store.</summary>
    Local = 2,

    /// <summary>A token obtained from a remote identity provider.</summary>
    Token = 3,

    /// <summary>A long-lived machine credential — an unattended or service install.</summary>
    MachineKey = 4,
}

/// <summary>
/// Who is performing this action. Immutable, and attached to the action request by
/// the security gateway before any module loads.
/// </summary>
/// <remarks>
/// <para>
/// THE TENANT ID IS A HINT, NOT AUTHORITY. The kernel carries
/// <see cref="TenantId"/> and nothing more: it does not resolve tenants, own a
/// registry, or know what a tenant database is. Authorization still keys on
/// (user, tenant, role/permission) re-checked against the store that owns
/// memberships. A signature proves a value was not tampered with in transit; it
/// does not prove the seat still exists.
/// </para>
/// <para>
/// AUTHORIZATION DOES NOT LIVE HERE. <see cref="HasPermission"/> answers "does
/// this credential carry that claim", which is a question about the credential.
/// Whether the operation is allowed is a question about the operation, and it is
/// decided in the SERVICE layer, where the entity being touched is known. A
/// gateway layer that tried to decide it would have to know every module's rules.
/// </para>
/// <para>
/// THE DISPLAY FIELDS ARE BEST-EFFORT. <see cref="Username"/>,
/// <see cref="Email"/>, <see cref="FullName"/> and <see cref="AvatarUrl"/> exist
/// so a window can render "signed in as …" without loading a user module. They
/// are filled at sign-in when available and are empty otherwise. Never make an
/// authorization decision from them.
/// </para>
/// </remarks>
public sealed class Identity
{
    private readonly HashSet<string> _roles;
    private readonly HashSet<string> _permissions;

    public Identity(
        string userId,
        string tenantId = "",
        IEnumerable<string>? roles = null,
        IEnumerable<string>? permissions = null,
        CredentialKind credential = CredentialKind.None,
        string username = "",
        string email = "",
        string fullName = "",
        string? avatarUrl = null)
    {
        UserId = userId ?? string.Empty;
        TenantId = tenantId ?? string.Empty;
        Credential = credential;
        Username = username ?? string.Empty;
        Email = email ?? string.Empty;
        FullName = fullName ?? string.Empty;
        AvatarUrl = avatarUrl;

        // Sets, not lists. A permission check runs on every mutating service call
        // and a role list grows with the application; O(n) scans of a string list
        // are the kind of cost that is invisible until a grid renders a thousand
        // rows and each one asks whether the user may edit it.
        _roles = new HashSet<string>(roles ?? Array.Empty<string>(), StringComparer.Ordinal);
        _permissions = new HashSet<string>(permissions ?? Array.Empty<string>(), StringComparer.Ordinal);
    }

    /// <summary>The user's stable id. Empty for a guest.</summary>
    public string UserId { get; }

    /// <summary>The tenant this credential was minted for. A HINT — see the type remarks.</summary>
    public string TenantId { get; }

    /// <summary>How the caller was authenticated.</summary>
    public CredentialKind Credential { get; }

    /// <summary>Login name, for display. Best-effort.</summary>
    public string Username { get; }

    /// <summary>Email, for display. Best-effort.</summary>
    public string Email { get; }

    /// <summary>Full name, for display. Best-effort.</summary>
    public string FullName { get; }

    /// <summary>Avatar URL or local path, for display. Best-effort.</summary>
    public string? AvatarUrl { get; }

    /// <summary>The roles this credential carries.</summary>
    public IReadOnlyCollection<string> Roles => _roles;

    /// <summary>The permissions this credential carries.</summary>
    public IReadOnlyCollection<string> Permissions => _permissions;

    /// <summary>Nobody is signed in.</summary>
    public bool IsGuest => UserId.Length == 0;

    /// <summary>Somebody is signed in.</summary>
    public bool IsAuthenticated => UserId.Length != 0;

    /// <summary>Does this credential carry the named role?</summary>
    public bool HasRole(string role) => _roles.Contains(role);

    /// <summary>Does this credential carry any of the named roles?</summary>
    public bool HasAnyRole(params string[] roles) => roles.Any(_roles.Contains);

    /// <summary>
    /// Does this credential carry the named permission?
    /// </summary>
    /// <remarks>
    /// <c>"*"</c> in the permission set satisfies everything, which is how the
    /// administrator credential is expressed. It is a property of the CREDENTIAL,
    /// not a bypass of the service-layer check that uses it.
    /// </remarks>
    public bool HasPermission(string permission) =>
        _permissions.Contains("*") || _permissions.Contains(permission);

    /// <summary>Does this credential carry all of the named permissions?</summary>
    public bool HasAllPermissions(params string[] permissions) => permissions.All(HasPermission);

    /// <summary>
    /// A copy with a different tenant. Returns a NEW instance — an identity is
    /// never mutated, because the one on an in-flight action must not change
    /// under the service reading it.
    /// </summary>
    public Identity WithTenant(string tenantId) =>
        new(UserId, tenantId, _roles, _permissions, Credential, Username, Email, FullName, AvatarUrl);

    // ── Factories ────────────────────────────────────────────────────────────

    /// <summary>Nobody signed in. What the loader binds when no layer resolved an identity.</summary>
    public static Identity Guest() => new(string.Empty, string.Empty, null, null, CredentialKind.None);

    /// <summary>An ordinary signed-in user. Intended for tests and for sign-in code.</summary>
    public static Identity AsUser(
        string userId,
        string tenantId = "tenant-1",
        IEnumerable<string>? roles = null,
        IEnumerable<string>? permissions = null,
        CredentialKind credential = CredentialKind.Local,
        string username = "",
        string email = "",
        string fullName = "") =>
        new(
            userId,
            tenantId,
            roles ?? new[] { "user" },
            permissions,
            credential,
            username,
            email,
            fullName);

    /// <summary>An administrator, carrying the <c>"*"</c> permission. Intended for tests.</summary>
    public static Identity AsAdmin(string tenantId = "tenant-1", string userId = "admin-user") =>
        new(userId, tenantId, new[] { "admin" }, new[] { "*" }, CredentialKind.Local);

    public override string ToString() =>
        IsGuest
            ? "Identity(guest)"
            : $"Identity({UserId}@{(TenantId.Length == 0 ? "-" : TenantId)}, {Credential})";
}
