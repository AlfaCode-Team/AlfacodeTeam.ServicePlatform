using System;

namespace AlfacodeTeam.ServicePlatform.Container;

/// <summary>
/// The read side of a container: everything a factory or a consumer needs, and
/// nothing that writes.
/// </summary>
/// <remarks>
/// <para>
/// Factories receive an <see cref="IResolver"/>, not the container, so a
/// <c>Register()</c> body cannot register anything from inside a factory. That
/// is not pedantry: a binding that registers other bindings while being
/// resolved makes the contents of the container depend on the ORDER actions ran
/// in, which is the single hardest class of bug to reproduce in a long-lived
/// desktop process.
/// </para>
/// <para>
/// The resolver a factory receives is also SCOPE-AWARE. It carries the
/// resolution context of the binding being built, so a nested
/// <c>resolver.Make&lt;T&gt;()</c> inherits the owning module's scope and can
/// reach that module's internal bindings. Calling
/// <c>container.Make&lt;T&gt;()</c> directly from a factory would start a fresh
/// resolution at kernel scope and lose that.
/// </para>
/// </remarks>
public interface IResolver
{
    /// <summary>Resolve a type.</summary>
    /// <exception cref="Exceptions.EntryNotFoundException">Nothing is bound and it cannot be autowired.</exception>
    /// <exception cref="Exceptions.BindingResolutionException">A binding exists but could not be built.</exception>
    /// <exception cref="Exceptions.ScopeViolationException">The binding is internal to another module.</exception>
    object Make(Type abstractType);

    /// <summary>Resolve a type.</summary>
    T Make<T>() where T : notnull;

    /// <summary>
    /// Is something EXPLICITLY bound for this type?
    /// </summary>
    /// <remarks>
    /// False does not mean <see cref="Make(Type)"/> will fail — a concrete class
    /// with a satisfiable constructor is autowired without ever being bound. The
    /// PHP kernel records a real defect from exactly this confusion: the event
    /// bus gated listener construction on <c>has()</c>, so every ordinary
    /// listener class was reported absent, built with <c>new</c> instead of the
    /// container, and threw for want of constructor arguments — logged as a
    /// broken listener rather than a dropped event. Use it to ask about
    /// configuration, never as a guard before resolving.
    /// </remarks>
    bool Has(Type abstractType);

    /// <summary>Is something explicitly bound for this type? See <see cref="Has(Type)"/>.</summary>
    bool Has<T>();

    /// <summary>
    /// Autowire a concrete type DIRECTLY, ignoring any binding registered for it.
    /// Its constructor parameters still resolve normally.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This exists because the obvious implementation of a type-to-type binding —
    /// "when asked for <c>IFoo</c>, <c>Make(Foo)</c>" — recurses forever the moment
    /// the abstract and the concrete are the same type, which is exactly what
    /// <c>BindInternal&lt;InvoiceRepository&gt;()</c> asks for. The cycle detector
    /// would catch it and report a circular dependency, sending the reader to look
    /// for a cycle in their own constructors that does not exist.
    /// </para>
    /// <para>
    /// It is also the more predictable rule in its own right: a binding that names
    /// an implementation should construct that implementation, not re-enter
    /// resolution and reach a different one. Bind a factory when indirection is
    /// what you want.
    /// </para>
    /// </remarks>
    object Build(Type concreteType);
}
