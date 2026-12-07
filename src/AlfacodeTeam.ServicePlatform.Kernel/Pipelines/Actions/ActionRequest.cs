using System;
using System.Collections.Generic;
using System.Threading;
using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Manifest;
using AlfacodeTeam.ServicePlatform.Security;

namespace AlfacodeTeam.ServicePlatform.Pipelines.Actions;

/// <summary>
/// One thing the application has been asked to do. The desktop counterpart of the
/// PHP kernel's <c>Request</c>.
/// </summary>
/// <remarks>
/// <para>
/// IMMUTABLE. Every mutator returns a NEW instance; the original is untouched.
/// A pipeline stage that enriches the request hands the enriched copy to the next
/// stage, so no stage can retroactively change what an outer stage observed. The
/// PHP kernel needs this for OpenSwoole coroutine safety; here it is what lets two
/// actions run concurrently on the thread pool without sharing anything.
/// </para>
/// <para>
/// TYPED, WHERE HTTP COULD NOT BE. The PHP request exposes
/// <c>input('title')</c>, <c>integer('page')</c>, <c>boolean('active')</c> —
/// string-keyed accessors with coercion, because HTTP delivers a bag of strings
/// and there is nothing better to be had. A desktop action is dispatched from
/// code in the same process, so its input is a real object:
/// <see cref="Payload"/> carries a DTO the compiler has already checked. There is
/// no <c>input(string)</c> here, and that is the point — a renamed field is a
/// build error rather than a silent <c>null</c>.
/// </para>
/// <para>
/// WHAT THE PIPELINE FILLS IN. <see cref="CorrelationId"/> is stamped first;
/// <see cref="Identity"/> by the security stage; <see cref="Descriptor"/> by the
/// resolve stage; <see cref="Container"/> by the load stage. Before its stage has
/// run, each is empty or <c>null</c> — a controller always sees all of them set.
/// </para>
/// </remarks>
public sealed class ActionRequest
{
    private static readonly IReadOnlyDictionary<string, object?> EmptyAttributes =
        new Dictionary<string, object?>(0);

    private ActionRequest(
        string name,
        object? payload,
        Identity identity,
        string correlationId,
        CompiledAction? descriptor,
        ModuleContainer? container,
        IReadOnlyDictionary<string, object?> attributes,
        CancellationToken cancellationToken)
    {
        Name = name;
        Payload = payload;
        Identity = identity;
        CorrelationId = correlationId;
        Descriptor = descriptor;
        Container = container;
        Attributes = attributes;
        CancellationToken = cancellationToken;
    }

    /// <summary>The action name being dispatched, e.g. <c>invoice.create</c>.</summary>
    public string Name { get; }

    /// <summary>
    /// The typed input object, or <c>null</c> for an action that takes none.
    /// Read it with <see cref="PayloadAs{T}"/>.
    /// </summary>
    public object? Payload { get; }

    /// <summary>
    /// Who is doing this. Never <c>null</c> — an unauthenticated dispatch carries
    /// <see cref="Security.Identity.Guest"/>, so no caller has to null-check and
    /// then get the guest case wrong.
    /// </summary>
    public Identity Identity { get; }

    /// <summary>
    /// The id that ties this dispatch to its log lines and to any error a user
    /// sees. Stamped by the first stage, so it exists even for a failure raised
    /// before anything else ran.
    /// </summary>
    public string CorrelationId { get; }

    /// <summary>
    /// The compiled action this request resolved to. <c>null</c> until the resolve
    /// stage has run.
    /// </summary>
    public CompiledAction? Descriptor { get; }

    /// <summary>
    /// The per-action container. <c>null</c> until the load stage has run.
    /// </summary>
    public ModuleContainer? Container { get; }

    /// <summary>
    /// Free-form annotations a module's own stage attached — the counterpart of
    /// the PHP request's attribute bag, kept for the SAME reason: a plugin needs
    /// somewhere to put a value the kernel has no business knowing about (a
    /// resolved locale, a tenant handle, a feature flag) without the kernel
    /// growing a property for it.
    /// </summary>
    public IReadOnlyDictionary<string, object?> Attributes { get; }

    /// <summary>
    /// Cancellation for this action.
    /// </summary>
    /// <remarks>
    /// There is no counterpart in the PHP kernel, and it is not decoration. On the
    /// desktop the user is present while the work runs: they close the dialog,
    /// they navigate away, they hit Escape. An action that cannot be cancelled
    /// means a window that will not close and a progress bar nobody can stop.
    /// It is threaded all the way to the ports for that reason.
    /// </remarks>
    public CancellationToken CancellationToken { get; }

    // ── Construction ─────────────────────────────────────────────────────────

    /// <summary>Build a request for an action.</summary>
    public static ActionRequest For(
        string name,
        object? payload = null,
        Identity? identity = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return new ActionRequest(
            name,
            payload,
            identity ?? Identity.Guest(),
            string.Empty,
            descriptor: null,
            container: null,
            EmptyAttributes,
            cancellationToken);
    }

    // ── Reading the payload ──────────────────────────────────────────────────

    /// <summary>
    /// The payload as <typeparamref name="T"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// There is no payload, or it is a different type. This throws rather than
    /// returning <c>null</c>: a handler that silently receives nothing writes an
    /// empty record and reports success.
    /// </exception>
    public T PayloadAs<T>()
    {
        if (Payload is T typed)
        {
            return typed;
        }

        if (Payload is null)
        {
            throw new InvalidOperationException(
                $"Action [{Name}] was dispatched with no payload, but its handler expects "
                + $"{typeof(T).Name}. Pass it: kernel.Actions.DispatchAsync(\"{Name}\", new {typeof(T).Name}(...)).");
        }

        throw new InvalidOperationException(
            $"Action [{Name}] was dispatched with a {Payload.GetType().Name} payload, but its handler "
            + $"expects {typeof(T).Name}.");
    }

    /// <summary>The payload as <typeparamref name="T"/>, or <c>false</c> if absent or another type.</summary>
    public bool TryGetPayload<T>(out T? payload)
    {
        if (Payload is T typed)
        {
            payload = typed;
            return true;
        }

        payload = default;
        return false;
    }

    // ── Reading attributes ───────────────────────────────────────────────────

    /// <summary>An attribute as <typeparamref name="T"/>, or <paramref name="fallback"/>.</summary>
    public T? Attribute<T>(string key, T? fallback = default) =>
        Attributes.TryGetValue(key, out var value) && value is T typed ? typed : fallback;

    /// <summary>Is the attribute present?</summary>
    public bool HasAttribute(string key) => Attributes.ContainsKey(key);

    // ── Immutable mutators ───────────────────────────────────────────────────

    /// <summary>This request with an identity attached. Returns a new instance.</summary>
    public ActionRequest WithIdentity(Identity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        return new ActionRequest(
            Name, Payload, identity, CorrelationId, Descriptor, Container, Attributes, CancellationToken);
    }

    /// <summary>This request with a correlation id. Returns a new instance.</summary>
    public ActionRequest WithCorrelationId(string correlationId) =>
        new(Name, Payload, Identity, correlationId ?? string.Empty, Descriptor, Container, Attributes, CancellationToken);

    /// <summary>This request bound to its resolved action. Returns a new instance.</summary>
    public ActionRequest WithDescriptor(CompiledAction descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        return new ActionRequest(
            Name, Payload, Identity, CorrelationId, descriptor, Container, Attributes, CancellationToken);
    }

    /// <summary>This request bound to its per-action container. Returns a new instance.</summary>
    public ActionRequest WithContainer(ModuleContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);

        return new ActionRequest(
            Name, Payload, Identity, CorrelationId, Descriptor, container, Attributes, CancellationToken);
    }

    /// <summary>This request with one more attribute. Returns a new instance.</summary>
    public ActionRequest WithAttribute(string key, object? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        var merged = new Dictionary<string, object?>(Attributes.Count + 1);
        foreach (var pair in Attributes)
        {
            merged[pair.Key] = pair.Value;
        }

        merged[key] = value;

        return new ActionRequest(
            Name, Payload, Identity, CorrelationId, Descriptor, Container, merged, CancellationToken);
    }

    /// <summary>This request with a cancellation token. Returns a new instance.</summary>
    public ActionRequest WithCancellation(CancellationToken cancellationToken) =>
        new(Name, Payload, Identity, CorrelationId, Descriptor, Container, Attributes, cancellationToken);

    // ── Convenience for handlers and stages ──────────────────────────────────

    /// <summary>
    /// The per-action container, or a clear failure if the load stage has not run.
    /// </summary>
    /// <remarks>
    /// A stage registered in the wrong slot is the realistic way to reach this —
    /// an <c>AfterSecurity</c> hook that wants a module service runs before any
    /// module is loaded. The message says so, rather than throwing
    /// <c>NullReferenceException</c> and leaving a reader to work out which of two
    /// things is null.
    /// </remarks>
    public ModuleContainer RequireContainer() =>
        Container ?? throw new InvalidOperationException(
            $"Action [{Name}] has no container yet. Modules are loaded by LoadStage, so a stage hooked "
            + "at AfterSecurity runs before any module service exists. Hook at AfterLoad (or later) if "
            + "you need to resolve one.");

    /// <summary>
    /// The resolved action, or a clear failure if the resolve stage has not run.
    /// </summary>
    public CompiledAction RequireDescriptor() =>
        Descriptor ?? throw new InvalidOperationException(
            $"Action [{Name}] has not been resolved yet. Only stages at AfterLoad or later can read the "
            + "descriptor; AfterSecurity runs before resolution.");

    public override string ToString() =>
        $"ActionRequest({Name}, {Identity}, correlation={(CorrelationId.Length == 0 ? "-" : CorrelationId)})";
}
