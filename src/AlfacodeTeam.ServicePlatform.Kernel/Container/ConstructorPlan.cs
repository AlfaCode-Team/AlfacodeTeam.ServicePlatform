using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;

namespace AlfacodeTeam.ServicePlatform.Container;

/// <summary>
/// Everything the container needs in order to construct one concrete type, worked
/// out once per type for the lifetime of the process.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS EXISTS. Autowiring a type used to re-derive the whole plan on every
/// single construction: <c>GetConstructors()</c> (a fresh array each call),
/// <c>GetParameters()</c> (a fresh <see cref="ParameterInfo"/> array each call, and
/// it was called twice), a LINQ <c>Max</c> plus <c>Where</c> plus <c>ToArray</c> to
/// pick the greediest, then <c>ParameterInfo.ParameterType</c> and
/// <c>HasDefaultValue</c> read per parameter per construction. None of it can change
/// after the type is loaded, and a per-action container means the work recurs for
/// every action rather than being amortised by a long-lived container.
/// </para>
/// <para>
/// THE CACHE IS STATIC, AND HAS TO BE. A <see cref="ModuleContainer"/> is a new
/// object per action, so a cache held on the container would be populated and thrown
/// away without ever being read a second time. Keying on <see cref="Type"/> is safe
/// to share: the plan describes the type's own metadata and says nothing about any
/// container's bindings. It is bounded by the number of types the application
/// constructs, which is fixed once the assemblies are loaded.
/// </para>
/// <para>
/// A FAILING TYPE IS CACHED TOO, as a message. "No public constructor" and "two
/// equally greedy constructors" are properties of the type, so re-deriving them per
/// attempt costs the same reflection to reach the same answer. The stored message
/// deliberately omits the resolution chain — that part is per-attempt, and the
/// caller appends it.
/// </para>
/// </remarks>
internal sealed class ConstructorPlan
{
    private static readonly ConcurrentDictionary<Type, ConstructorPlan> Cache = new();

    private ConstructorPlan(string failure)
    {
        Failure = failure;
        Parameters = Array.Empty<ParameterInfo>();
        ParameterTypes = Array.Empty<Type>();
        HasDefault = Array.Empty<bool>();
        Defaults = Array.Empty<object?>();
    }

    private ConstructorPlan(ConstructorInfo constructor)
    {
        Constructor = constructor;
        Invoker = ConstructorInvoker.Create(constructor);
        Parameters = constructor.GetParameters();

        var count = Parameters.Length;
        ParameterTypes = new Type[count];
        HasDefault = new bool[count];
        Defaults = new object?[count];

        for (var i = 0; i < count; i++)
        {
            var parameter = Parameters[i];
            ParameterTypes[i] = parameter.ParameterType;
            HasDefault[i] = parameter.HasDefaultValue;

            // ParameterInfo.DefaultValue is itself reflection, and for a parameter
            // with no default it THROWS rather than returning null — so it is only
            // read where HasDefaultValue said there is one.
            Defaults[i] = parameter.HasDefaultValue ? parameter.DefaultValue : null;
        }
    }

    /// <summary>Why this type cannot be constructed, or <c>null</c> when it can.</summary>
    public string? Failure { get; }

    /// <summary>The chosen constructor. <c>null</c> when <see cref="Failure"/> is set.</summary>
    public ConstructorInfo? Constructor { get; }

    /// <summary>
    /// The chosen constructor, pre-resolved for invocation. <c>null</c> when
    /// <see cref="Failure"/> is set.
    /// </summary>
    /// <remarks>
    /// <see cref="ConstructorInvoker"/> (BCL, no package) does the argument
    /// marshalling and access checks ONCE, at <c>Create</c>, where
    /// <see cref="ConstructorInfo.Invoke(object?[])"/> redoes them on every call. It
    /// also propagates a constructor's exception directly instead of wrapping it in a
    /// <see cref="TargetInvocationException"/>, which saves an allocation and keeps
    /// the original stack — see <c>Container.Invoke</c>, which handles both shapes.
    /// </remarks>
    public ConstructorInvoker? Invoker { get; }

    /// <summary>The constructor's parameters, for error messages.</summary>
    public ParameterInfo[] Parameters { get; }

    /// <summary>Each parameter's type, so resolution does not re-read the metadata.</summary>
    public Type[] ParameterTypes { get; }

    /// <summary>Whether each parameter is optional.</summary>
    public bool[] HasDefault { get; }

    /// <summary>Each optional parameter's default value; <c>null</c> for the rest.</summary>
    public object?[] Defaults { get; }

    /// <summary>The plan for a type, computed on first use and cached thereafter.</summary>
    public static ConstructorPlan For(Type type) => Cache.GetOrAdd(type, static t => Build(t));

    private static ConstructorPlan Build(Type type)
    {
        var constructors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);

        if (constructors.Length == 0)
        {
            return new ConstructorPlan(
                $"{Describe(type)} has no public constructor, so the container cannot build it."
                + "\nGive it a public constructor, or bind a factory for it.");
        }

        if (constructors.Length == 1)
        {
            return new ConstructorPlan(constructors[0]);
        }

        var widest = constructors.Max(static c => c.GetParameters().Length);
        var candidates = constructors.Where(c => c.GetParameters().Length == widest).ToArray();

        if (candidates.Length > 1)
        {
            return new ConstructorPlan(
                $"{Describe(type)} has {candidates.Length} public constructors that each take {widest} "
                + "parameters, so there is no single greediest one to choose."
                + "\nLeave one public constructor, or bind an explicit factory that picks.");
        }

        // The greediest constructor, and NO fallback to a narrower one when it cannot
        // be satisfied. A container that quietly falls back builds an object with
        // collaborators the author did not choose, and the first symptom is a feature
        // that silently does nothing.
        return new ConstructorPlan(candidates[0]);
    }

    private static string Describe(Type type) => type.FullName ?? type.Name;
}
