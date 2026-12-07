using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Ports;

namespace AlfacodeTeam.ServicePlatform.Boot.Stages;

/// <summary>
/// Installs the kernel's own port defaults, then verifies that every port a module
/// declared is bound.
/// </summary>
/// <remarks>
/// <para>
/// IT NEVER RESOLVES A PORT, only checks that one is registered. Resolving would
/// construct every adapter at startup — opening the database connection, creating
/// the cache, touching the filesystem — which is exactly what lazy port factories
/// exist to avoid. An application that never performs a database action should
/// never open a connection, and a validation stage that forced one would make the
/// laziness pointless.
/// </para>
/// <para>
/// ONE PORT IS DEFAULTED: <see cref="IClockPort"/>. It is stateless, has one
/// obviously correct implementation, and every expiry and schedule in the
/// application depends on it — so requiring it to be bound by hand would be
/// ceremony with one right answer. Every other port is the application's to
/// provide, because there is no default that is right for everyone.
/// </para>
/// </remarks>
public sealed class RegisterPortsStage : IBootStage
{
    /// <inheritdoc />
    public string Name => "register-ports";

    /// <inheritdoc />
    public void Run(BootContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!context.Core.Has<IClockPort>())
        {
            context.Core.Instance<IClockPort>(SystemClock.Instance);
        }

        AssertDeclaredPortsAreBound(context);
    }

    private static void AssertDeclaredPortsAreBound(BootContext context)
    {
        var problems = new List<string>();

        foreach (var moduleType in context.ModuleTypes)
        {
            var manifest = context.ManifestFor(moduleType);

            foreach (var declaration in manifest.Ports)
            {
                var portType = ResolvePortType(declaration, moduleType);

                if (portType is null)
                {
                    problems.Add(
                        $"[{manifest.Name}] declares the port \"{declaration}\", which is not a type the "
                        + "kernel or that module's assembly contains. Check the spelling — it should be "
                        + "an interface name such as \"IDatabasePort\".");
                    continue;
                }

                if (!portType.IsInterface)
                {
                    problems.Add(
                        $"[{manifest.Name}] declares the port \"{declaration}\", which is "
                        + $"{portType.FullName} — a concrete type, not an interface. A port is the "
                        + "CONTRACT; binding a concrete type couples the module to one adapter.");
                    continue;
                }

                if (!context.Core.Has(portType))
                {
                    problems.Add(
                        $"[{manifest.Name}] needs {portType.Name}, which nothing has bound");
                }
            }
        }

        if (problems.Count == 0)
        {
            return;
        }

        var bound = context.Core.BoundPortNames();

        throw new BootException(
            "Modules declare ports that are not available:\n  "
            + string.Join("\n  ", problems)
            + "\n\nBind them in the application bootstrap:\n"
            + "  Kernel.Configure().WithPorts(ports => ports.Bind<IDatabasePort>(_ => new SqliteAdapter(...)))\n"
            + "Currently bound: "
            + (bound.Count == 0 ? "(nothing)" : string.Join(", ", bound)));
    }

    /// <summary>
    /// Find a port interface by name: the kernel's own ports first, then the
    /// declaring module's assembly.
    /// </summary>
    /// <remarks>
    /// The kernel first, because <c>"IDatabasePort"</c> in a manifest almost always
    /// means the kernel's. A module defining its OWN port interface — which is
    /// legitimate for a capability the kernel has no opinion about — is found in
    /// the second pass.
    /// </remarks>
    private static Type? ResolvePortType(string declaration, Type moduleType)
    {
        var name = declaration.Trim();

        if (name.Length == 0)
        {
            return null;
        }

        var kernelPorts = typeof(IClockPort).Assembly;

        var fromKernel = kernelPorts
            .GetTypes()
            .FirstOrDefault(t => t.IsInterface
                && (string.Equals(t.Name, name, StringComparison.Ordinal)
                    || string.Equals(t.FullName, name, StringComparison.Ordinal)));

        if (fromKernel is not null)
        {
            return fromKernel;
        }

        if (name.Contains('.', StringComparison.Ordinal))
        {
            var qualified = moduleType.Assembly.GetType(name, throwOnError: false)
                ?? Type.GetType(name, throwOnError: false);

            if (qualified is not null)
            {
                return qualified;
            }
        }

        Type[] types;
        try
        {
            types = moduleType.Assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            types = e.Types.Where(static t => t is not null).Select(static t => t!).ToArray();
        }

        return types.FirstOrDefault(t => t.IsInterface
            && (string.Equals(t.Name, name, StringComparison.Ordinal)
                || string.Equals(t.FullName, name, StringComparison.Ordinal)));
    }
}

/// <summary>Diagnostics over the application-lifetime container.</summary>
internal static class CoreContainerDiagnostics
{
    /// <summary>
    /// The names of every kernel port interface that is currently bound.
    /// </summary>
    /// <remarks>
    /// Used only in the "port not bound" failure, where listing what IS bound is
    /// usually enough to see the mistake — a typo, or a port bound under its
    /// concrete type.
    /// </remarks>
    internal static IReadOnlyList<string> BoundPortNames(this CoreContainer core)
    {
        var kernelPorts = typeof(IClockPort).Assembly
            .GetTypes()
            .Where(static t => t.IsInterface && t.Namespace is not null && t.Namespace.EndsWith(".Ports", StringComparison.Ordinal));

        return kernelPorts
            .Where(core.Has)
            .Select(static t => t.Name)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();
    }
}
