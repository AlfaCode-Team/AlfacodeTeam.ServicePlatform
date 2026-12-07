using System;
using System.Collections.Generic;
using System.Linq;
using AlfacodeTeam.ServicePlatform.Exceptions;

namespace AlfacodeTeam.ServicePlatform.Container;

/// <summary>
/// The state of ONE resolution: what is currently in flight, and whose module
/// scope is asking.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS IS A PARAMETER AND NOT A FIELD. The PHP kernel keeps the equivalent
/// scope stack on the container instance and unwinds it in a <c>finally</c>,
/// which is correct for PHP because a request is strictly sequential. This port
/// is async: an action can legitimately resolve two services inside a
/// <c>Task.WhenAll</c>, and two concurrent resolutions sharing one mutable stack
/// on the container would interleave their pushes. The result would not be an
/// exception — it would be module A's dependency resolved under module B's
/// scope, which either throws a confusing <see cref="ScopeViolationException"/>
/// or, worse, silently succeeds and hands one module another's internals.
/// </para>
/// <para>
/// Threading the state through the call makes concurrent resolution correct by
/// construction: each top-level <c>Make()</c> gets its own context, and nothing
/// is shared.
/// </para>
/// <para>
/// A context is NOT thread-safe and is not meant to be: it belongs to one
/// resolution, which is one synchronous call tree.
/// </para>
/// </remarks>
public sealed class ResolutionContext
{
    private const int MaxDepth = 64;

    /// <summary>What a chain entry represents.</summary>
    private enum Phase
    {
        /// <summary>Looking up and running the BINDING registered for a contract.</summary>
        Resolving,

        /// <summary>Invoking the CONSTRUCTOR of a concrete type.</summary>
        Building,
    }

    /// <summary>
    /// The in-flight chain, innermost last. Phase is tracked per entry.
    /// </summary>
    /// <remarks>
    /// THE PHASE IS THE WHOLE POINT, and conflating the two was a fatal bug.
    /// "Resolve the binding for T" and "construct T" are two different things
    /// that legitimately nest, and the single most common registration in the
    /// whole framework does exactly that:
    /// <code>
    /// container.BindInternal&lt;InvoiceRepository&gt;();
    /// // → a binding for InvoiceRepository whose factory CONSTRUCTS InvoiceRepository
    /// </code>
    /// With one undifferentiated stack, the factory pushed
    /// <c>InvoiceRepository</c>, the constructor pushed it again, the second push
    /// saw a duplicate, and every such registration failed with
    /// "circular dependency" — sending the reader to hunt for a cycle in their
    /// own constructors that did not exist.
    /// <para>
    /// Tracking the phase keeps every REAL cycle detected, because a real cycle
    /// repeats within one phase: a constructor that transitively needs its own
    /// type repeats in <see cref="Phase.Building"/>, and a factory that resolves
    /// its own contract repeats in <see cref="Phase.Resolving"/>.
    /// </para>
    /// </remarks>
    private readonly List<(Type Type, Phase Phase)> _chain = new(8);

    private readonly List<string> _scopes = new(4);

    /// <param name="callerScope">
    /// The module domain on whose behalf the resolution starts. Empty means
    /// kernel scope, which can reach public bindings and ports but no module's
    /// internals.
    /// </param>
    public ResolutionContext(string callerScope = "")
    {
        if (!string.IsNullOrEmpty(callerScope))
        {
            _scopes.Add(callerScope);
        }
    }

    /// <summary>The scope currently asking. Empty is kernel scope.</summary>
    public string CallerScope => _scopes.Count == 0 ? string.Empty : _scopes[^1];

    /// <summary>How deep this resolution currently is. Diagnostic.</summary>
    public int Depth => _chain.Count;

    /// <summary>
    /// Enter a module's scope for the duration of a binding's construction, so
    /// its own dependencies resolve as that module.
    /// </summary>
    public void PushScope(string scope) => _scopes.Add(scope);

    /// <summary>Leave the scope pushed by <see cref="PushScope"/>.</summary>
    public void PopScope()
    {
        if (_scopes.Count > 0)
        {
            _scopes.RemoveAt(_scopes.Count - 1);
        }
    }

    /// <summary>
    /// Record that the BINDING for <paramref name="type"/> is being resolved.
    /// </summary>
    /// <exception cref="CircularDependencyException">
    /// Its own factory is already resolving the same contract.
    /// </exception>
    public void PushResolving(Type type) => Push(type, Phase.Resolving);

    /// <summary>
    /// Record that <paramref name="type"/> is being CONSTRUCTED.
    /// </summary>
    /// <exception cref="CircularDependencyException">
    /// Its constructor transitively needs itself.
    /// </exception>
    public void PushBuilding(Type type) => Push(type, Phase.Building);

    /// <summary>Remove the innermost chain entry.</summary>
    public void Pop()
    {
        if (_chain.Count > 0)
        {
            _chain.RemoveAt(_chain.Count - 1);
        }
    }

    private void Push(Type type, Phase phase)
    {
        foreach (var entry in _chain)
        {
            if (entry.Phase == phase && entry.Type == type)
            {
                throw new CircularDependencyException(
                    "Circular dependency while "
                    + (phase == Phase.Building ? "constructing" : "resolving")
                    + ": " + DescribeChain(type)
                    + "\nOne of these must stop asking for the other. The usual fixes are to depend on a "
                    + "published contract instead of a concrete class, or to move the shared work into a "
                    + "third type both can depend on.");
            }
        }

        if (_chain.Count >= MaxDepth)
        {
            throw new BindingResolutionException(
                $"Resolution nested more than {MaxDepth} deep while reaching {type.FullName}.\n"
                + "  Chain: " + DescribeChain(type)
                + "\nThis is almost always a dependency cycle that a factory hides from the cycle check "
                + "by resolving lazily.");
        }

        _chain.Add((type, phase));
    }

    /// <summary>
    /// The resolution chain as text, for an error message. This is the single most
    /// useful thing a container failure can say, and the reason the chain is
    /// tracked at all.
    /// </summary>
    public string DescribeChain(Type? andThen = null)
    {
        var parts = _chain.Select(static entry =>
            entry.Phase == Phase.Building ? entry.Type.Name + "(ctor)" : entry.Type.Name);

        var chain = string.Join(" -> ", parts);

        if (andThen is null)
        {
            return chain.Length == 0 ? "(nothing)" : chain;
        }

        return chain.Length == 0 ? andThen.Name : chain + " -> " + andThen.Name;
    }
}
