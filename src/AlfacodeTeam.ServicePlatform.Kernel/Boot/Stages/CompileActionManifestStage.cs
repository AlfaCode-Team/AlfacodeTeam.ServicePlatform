using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Manifest;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;
using AlfacodeTeam.ServicePlatform.Security;

namespace AlfacodeTeam.ServicePlatform.Boot.Stages;

/// <summary>
/// Compiles every declared action into a ready-to-dispatch descriptor.
/// </summary>
/// <remarks>
/// <para>
/// This stage does all the work that would otherwise happen on the first click:
/// groups are expanded into flat actions, filter arguments are parsed, handler
/// types are found, methods are located, return shapes are classified and
/// parameters are bound. After it, dispatching is a dictionary lookup and a
/// reflective call.
/// </para>
/// <para>
/// HANDLERS ARE ALWAYS VERIFIED. The PHP kernel makes its equivalent check opt-in
/// and off in production, because verifying a handler there means forcing the
/// autoloader to load every controller class in the application. .NET has already
/// loaded the assembly in order to read its embedded manifest, so the check costs
/// almost nothing — and it converts "that button does nothing on the installed
/// build" into a failure on the developer's machine, which for shipped desktop
/// software is the whole game.
/// </para>
/// <para>
/// THE THREE VERBS, applied in this order:
/// </para>
/// <list type="number">
/// <item><description>
/// module actions compile first; two MODULES claiming one name is a hard failure,
/// because whichever won would depend on registration order;
/// </description></item>
/// <item><description>
/// the application's disable policy then REMOVES actions, so a name can be freed;
/// </description></item>
/// <item><description>
/// application actions compile last and OVERRIDE, because the application
/// deploying a module is the final authority on what it exposes.
/// </description></item>
/// </list>
/// <para>
/// That ordering is what lets an application veto a module's action and declare
/// its own on the freed name without a duplicate failure.
/// </para>
/// <para>
/// A CONSEQUENCE WORTH KNOWING: every module action is fully compiled — handler
/// found, method located, signature checked — BEFORE the disable policy removes
/// any of them. So disabling an action does NOT suppress a boot failure in its
/// handler; a module shipping a broken action still fails the boot even for an
/// application that has turned that action off.
/// </para>
/// <para>
/// That is the deliberate choice, for two reasons. The policy is validated
/// against the real action names — an entry matching nothing fails the boot —
/// which requires knowing what the real names ARE, so compilation has to come
/// first. And the alternative lets a broken handler hide behind a disable entry
/// indefinitely, surfacing only for whoever eventually re-enables it. The cost is
/// that "turn off the module's broken action" is not a workaround for the module
/// being broken; removing the module from <c>WithModules</c> is.
/// </para>
/// </remarks>
public sealed class CompileActionManifestStage : IBootStage
{
    /// <inheritdoc />
    public string Name => "compile-actions";

    /// <inheritdoc />
    public void Run(BootContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // name -> (descriptor, which module declared it), so a duplicate can name
        // both claimants.
        var declared = new Dictionary<string, (CompiledAction Action, string Source)>(StringComparer.Ordinal);
        var duplicates = new List<string>();

        foreach (var moduleType in context.ModuleTypes)
        {
            var manifest = context.ManifestFor(moduleType);

            foreach (var flattened in Flatten(manifest))
            {
                var compiled = Compile(flattened, manifest, moduleType, context);

                if (declared.TryGetValue(compiled.Name, out var existing))
                {
                    duplicates.Add(
                        $"[{compiled.Name}] is declared by {existing.Source} and by {manifest.Source}");
                    continue;
                }

                declared[compiled.Name] = (compiled, manifest.Source);
            }
        }

        if (duplicates.Count > 0)
        {
            throw new BootException(
                "Two modules declare the same action name:\n  "
                + string.Join("\n  ", duplicates)
                + "\n\nAn action name is a flat, application-wide namespace. Whichever won would depend "
                + "on module registration order, so rename one — a group \"name\" prefix is the usual "
                + "way. If the application means to REPLACE a module's action, declare it with "
                + "WithActions(...) instead; those compile last and override.");
        }

        ApplyDisablePolicy(context, declared);

        foreach (var pair in declared)
        {
            context.Actions[pair.Key] = pair.Value.Action;
        }

        CompileApplicationActions(context);
    }

    // ── Group expansion ──────────────────────────────────────────────────────

    /// <summary>One action after its module-wide and group settings are folded in.</summary>
    private sealed record Flattened(
        string Name,
        string Handler,
        IReadOnlyList<string> Filters,
        IReadOnlyList<string> Requires,
        string Description);

    private static IEnumerable<Flattened> Flatten(ModuleManifest manifest)
    {
        foreach (var action in manifest.Actions)
        {
            yield return Fold(
                manifest.ActionPrefix,
                manifest.ActionFilters,
                manifest.ActionRequires,
                action);
        }

        foreach (var group in manifest.Groups)
        {
            foreach (var flattened in FlattenGroup(
                group,
                manifest.ActionPrefix,
                manifest.ActionFilters,
                manifest.ActionRequires))
            {
                yield return flattened;
            }
        }
    }

    private static IEnumerable<Flattened> FlattenGroup(
        ActionGroupDeclaration group,
        string inheritedPrefix,
        IReadOnlyList<string> inheritedFilters,
        IReadOnlyList<string> inheritedRequires)
    {
        // Concatenated outward-in, so an inner group's prefix follows an outer
        // group's. Nothing subtracts: an inner group cannot strip a filter an
        // outer one added. Removal is the application's prerogative and lives in
        // the disable policy.
        var prefix = inheritedPrefix + group.Name;
        var filters = inheritedFilters.Concat(group.Filters).ToArray();
        var requires = inheritedRequires.Concat(group.Requires).ToArray();

        foreach (var action in group.Actions)
        {
            yield return Fold(prefix, filters, requires, action);
        }

        foreach (var nested in group.Groups)
        {
            foreach (var flattened in FlattenGroup(nested, prefix, filters, requires))
            {
                yield return flattened;
            }
        }
    }

    private static Flattened Fold(
        string prefix,
        IReadOnlyList<string> inheritedFilters,
        IReadOnlyList<string> inheritedRequires,
        ActionDeclaration action) =>
        new(
            prefix + action.Name,
            action.Handler,
            MergeFilters(inheritedFilters, action.Filters),
            inheritedRequires.Concat(action.Requires).Distinct(StringComparer.Ordinal).ToArray(),
            action.Description);

    /// <summary>
    /// Merge inherited and own filters, de-duplicated BY ALIAS.
    /// </summary>
    /// <remarks>
    /// An action re-declaring an alias REPLACES the inherited one rather than
    /// adding a second copy — so <c>throttle:5,1</c> on the action beats
    /// <c>throttle:60,1</c> on the group instead of running the limiter twice with
    /// two different limits. The POSITION of the first occurrence is kept, so
    /// ordering stays as the group author wrote it.
    /// </remarks>
    private static IReadOnlyList<string> MergeFilters(
        IReadOnlyList<string> inherited,
        IReadOnlyList<string> own)
    {
        var order = new List<string>(inherited.Count + own.Count);
        var byAlias = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var declaration in inherited.Concat(own))
        {
            var alias = FilterSpec.Parse(declaration).Alias;

            if (alias.Length == 0)
            {
                continue;
            }

            if (!byAlias.ContainsKey(alias))
            {
                order.Add(alias);
            }

            byAlias[alias] = declaration;
        }

        return order.Select(alias => byAlias[alias]).ToArray();
    }

    // ── Compilation ──────────────────────────────────────────────────────────

    private static CompiledAction Compile(
        Flattened action,
        ModuleManifest manifest,
        Type moduleType,
        BootContext context)
    {
        var where = $"action [{action.Name}] in {manifest.Source}";

        if (string.IsNullOrWhiteSpace(action.Name))
        {
            throw new BootException($"An action in {manifest.Source} has an empty name.");
        }

        ValidateRequires(action.Requires, where, context);

        var handler = HandlerBinder.Bind(action.Handler, moduleType, where);

        return new CompiledAction
        {
            Name = action.Name,
            Solves = manifest.Solves,
            ControllerType = handler.Controller,
            Method = handler.Method,
            ReturnKind = handler.ReturnKind,
            Parameters = handler.Parameters,
            Filters = action.Filters.Select(FilterSpec.Parse).ToArray(),
            Requires = action.Requires,
            GraphKey = GraphKey(manifest.Solves, action.Requires),
            Description = action.Description,
        };
    }

    private static void CompileApplicationActions(BootContext context)
    {
        foreach (var action in context.ApplicationActions)
        {
            var where = $"application action [{action.Name}]";

            if (string.IsNullOrWhiteSpace(action.Name))
            {
                throw new BootException("An application action has an empty name.");
            }

            ValidateRequires(action.Requires, where, context);

            var handler = HandlerBinder.Bind(action.Controller, action.Method, where);

            // Overwrites a module action of the same name, deliberately. The
            // disable policy has already run, so this is the application either
            // replacing an action it vetoed or shadowing one on purpose.
            context.Actions[action.Name] = new CompiledAction
            {
                Name = action.Name,
                Solves = KernelScopes.Application,
                ControllerType = handler.Controller,
                Method = handler.Method,
                ReturnKind = handler.ReturnKind,
                Parameters = handler.Parameters,
                Filters = action.Filters.Select(FilterSpec.Parse).ToArray(),
                Requires = action.Requires,
                GraphKey = GraphKey(KernelScopes.Application, action.Requires),
                Description = action.Description,
            };
        }
    }

    private static void ValidateRequires(IReadOnlyList<string> requires, string where, BootContext context)
    {
        var unknown = requires
            .Where(domain => !context.Services.ContainsKey(domain))
            .ToArray();

        if (unknown.Length == 0)
        {
            return;
        }

        throw new BootException(
            $"{where} requires module domains that no registered module solves: "
            + string.Join(", ", unknown)
            + "\nRegistered domains: "
            + string.Join(", ", context.Services.Keys.OrderBy(static k => k, StringComparer.Ordinal)));
    }

    /// <summary>
    /// The memoisation key for an action's dependency graph: its scope plus its
    /// extra requirements. Two actions in the same module with the same extras
    /// share one graph.
    /// </summary>
    private static string GraphKey(string solves, IReadOnlyList<string> requires) =>
        requires.Count == 0
            ? solves
            : solves + "|" + string.Join(",", requires.OrderBy(static r => r, StringComparer.Ordinal));

    // ── The disable policy ───────────────────────────────────────────────────

    private static void ApplyDisablePolicy(
        BootContext context,
        Dictionary<string, (CompiledAction Action, string Source)> declared)
    {
        if (context.DisabledActions.Count == 0)
        {
            return;
        }

        var unmatched = new List<string>();

        foreach (var spec in context.DisabledActions)
        {
            // A spec is EITHER one exact action name OR a module domain, which
            // disables everything that module declares — the whole-module off
            // switch.
            if (declared.Remove(spec))
            {
                continue;
            }

            var byDomain = declared
                .Where(pair => string.Equals(pair.Value.Action.Solves, spec, StringComparison.Ordinal))
                .Select(static pair => pair.Key)
                .ToArray();

            if (byDomain.Length == 0)
            {
                unmatched.Add(spec);
                continue;
            }

            foreach (var name in byDomain)
            {
                declared.Remove(name);
            }
        }

        if (unmatched.Count == 0)
        {
            return;
        }

        // The entry may name one of the APPLICATION's own actions, which is a
        // different mistake and gets a different answer. The disable policy exists
        // so an application can veto a MODULE's action without forking it; its own
        // actions it simply does not declare. Saying "matches no action" about a
        // name plainly sitting in WithActions(...) sends the reader looking for a
        // typo that is not there.
        var ownActions = context.ApplicationActions
            .Select(static a => a.Name)
            .Intersect(unmatched, StringComparer.Ordinal)
            .ToArray();

        if (ownActions.Length > 0)
        {
            throw new BootException(
                "These disable entries name actions this application declares itself:\n  "
                + string.Join("\n  ", ownActions)
                + "\n\nThe disable policy vetoes a MODULE's actions, so that an application can drop one "
                + "without forking the module. For an action of your own, remove it from WithActions(...) "
                + "instead — disabling it would mean declaring something and then declaring that it does "
                + "not exist.");
        }

        // A SPEC THAT MATCHES NOTHING FAILS THE BOOT. The alternative is the worst
        // outcome available: a misspelled disable entry looks like the action was
        // turned off, and it is still exposed. The PHP kernel fails on this for
        // the same reason, and notes that tightening a policy while leaving the
        // wider surface in place is the worst way for a security control to fail.
        throw new BootException(
            "These disable entries match no action and no module domain:\n  "
            + string.Join("\n  ", unmatched)
            + "\n\nA misspelled entry would look like the action was disabled while leaving it exposed, "
            + "so it fails the boot instead.\nDeclared actions: "
            + string.Join(", ", declared.Keys.OrderBy(static k => k, StringComparer.Ordinal)));
    }
}

/// <summary>
/// Finds and validates a handler method, and classifies its signature.
/// </summary>
/// <remarks>
/// Separated from the stage because it is the part with real rules in it, and
/// because its failures are the ones a module author reads most often.
/// </remarks>
internal static class HandlerBinder
{
    internal sealed record Bound(
        Type Controller,
        MethodInfo Method,
        HandlerReturnKind ReturnKind,
        IReadOnlyList<HandlerParameter> Parameters);

    /// <summary>Bind a <c>"Controller@Method"</c> declaration from a manifest.</summary>
    internal static Bound Bind(string handler, Type moduleType, string where)
    {
        if (string.IsNullOrWhiteSpace(handler))
        {
            throw new BootException($"{where} has an empty handler.");
        }

        var parts = handler.Split('@');

        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
        {
            throw new BootException(
                $"{where} has the handler \"{handler}\", which must be exactly "
                + "\"Controller@Method\" — one '@', a type name on the left, a method name on the right.");
        }

        var controller = ResolveControllerType(parts[0].Trim(), moduleType, where);
        return Bind(controller, parts[1].Trim(), where);
    }

    /// <summary>Bind a controller type and method name directly.</summary>
    internal static Bound Bind(Type controller, string methodName, string where)
    {
        ArgumentNullException.ThrowIfNull(controller);

        if (controller.IsAbstract || controller.IsInterface)
        {
            throw new BootException(
                $"{where} names {controller.FullName}, which is abstract or an interface and cannot be "
                + "constructed.");
        }

        var candidates = controller
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => string.Equals(m.Name, methodName, StringComparison.Ordinal) && !m.IsSpecialName)
            .ToArray();

        if (candidates.Length == 0)
        {
            var available = controller
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(static m => !m.IsSpecialName && m.DeclaringType != typeof(object))
                .Select(static m => m.Name)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static n => n, StringComparer.Ordinal)
                .ToArray();

            throw new BootException(
                $"{where} names the method \"{methodName}\" on {controller.FullName}, which has no such "
                + "public instance method.\n"
                + $"Public methods on that type: {(available.Length == 0 ? "(none)" : string.Join(", ", available))}");
        }

        if (candidates.Length > 1)
        {
            throw new BootException(
                $"{where} names \"{methodName}\" on {controller.FullName}, which has {candidates.Length} "
                + "overloads of it. A handler must be unambiguous — rename one, or give the action its own "
                + "method.");
        }

        var method = candidates[0];

        return new Bound(
            controller,
            method,
            ClassifyReturn(method, controller, where),
            ClassifyParameters(method, controller, where));
    }

    private static Type ResolveControllerType(string typeName, Type moduleType, string where)
    {
        var assembly = moduleType.Assembly;

        // A qualified name is taken at face value — the module's own assembly
        // first, then anywhere already loaded.
        if (typeName.Contains('.', StringComparison.Ordinal))
        {
            var direct = assembly.GetType(typeName, throwOnError: false)
                ?? Type.GetType(typeName, throwOnError: false);

            if (direct is not null)
            {
                return direct;
            }
        }

        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            // Partial results are genuinely useful here: the controller may well
            // be among the types that DID load, and reporting only "some types
            // failed" would hide that.
            types = e.Types.Where(static t => t is not null).Select(static t => t!).ToArray();
        }

        var matches = types
            .Where(t => t.IsClass
                && !t.IsAbstract
                && (string.Equals(t.Name, typeName, StringComparison.Ordinal)
                    || string.Equals(t.FullName, typeName, StringComparison.Ordinal)))
            .ToArray();

        if (matches.Length == 1)
        {
            return matches[0];
        }

        if (matches.Length == 0)
        {
            throw new BootException(
                $"{where} names the controller \"{typeName}\", which is not in "
                + $"{assembly.GetName().Name}.\n"
                + "A handler's type is resolved against the declaring module's own assembly. Check the "
                + "spelling, or write the fully-qualified name if the type is elsewhere.");
        }

        throw new BootException(
            $"{where} names the controller \"{typeName}\", and {assembly.GetName().Name} contains "
            + $"{matches.Length} types with that name:\n  "
            + string.Join("\n  ", matches.Select(static t => t.FullName))
            + "\nUse the fully-qualified name.");
    }

    /// <summary>
    /// Classify the return type, which must deliver an <see cref="ActionResult"/>.
    /// </summary>
    private static HandlerReturnKind ClassifyReturn(MethodInfo method, Type controller, string where)
    {
        var returnType = method.ReturnType;

        if (returnType == typeof(ActionResult))
        {
            return HandlerReturnKind.Synchronous;
        }

        if (returnType == typeof(Task<ActionResult>))
        {
            return HandlerReturnKind.Task;
        }

        if (returnType == typeof(ValueTask<ActionResult>))
        {
            return HandlerReturnKind.ValueTask;
        }

        var hint = returnType == typeof(void) || returnType == typeof(Task) || returnType == typeof(ValueTask)
            ? "\nA handler that has nothing to return still returns a result: ActionResult.NoContent(). "
              + "Returning void or a bare Task would leave the caller unable to tell success from failure, "
              + "which is the entire job of the result type."
            : string.Empty;

        throw new BootException(
            $"{where} binds {controller.Name}.{method.Name}, which returns {Describe(returnType)}.\n"
            + "A handler must return ActionResult, Task<ActionResult> or ValueTask<ActionResult>."
            + hint);
    }

    /// <summary>
    /// Classify each parameter by TYPE, so the execute stage can fill the argument
    /// array without inspecting anything.
    /// </summary>
    private static IReadOnlyList<HandlerParameter> ClassifyParameters(
        MethodInfo method,
        Type controller,
        string where)
    {
        var parameters = method.GetParameters();

        if (parameters.Length == 0)
        {
            return Array.Empty<HandlerParameter>();
        }

        var classified = new List<HandlerParameter>(parameters.Length);
        var payloadParameter = (string?)null;

        foreach (var parameter in parameters)
        {
            var type = parameter.ParameterType;

            if (type == typeof(ActionRequest))
            {
                classified.Add(new HandlerParameter(
                    HandlerParameterKind.Request, type, parameter.Name ?? "request", parameter.IsOptional));
                continue;
            }

            if (type == typeof(CancellationToken))
            {
                classified.Add(new HandlerParameter(
                    HandlerParameterKind.CancellationToken, type, parameter.Name ?? "cancellationToken", parameter.IsOptional));
                continue;
            }

            if (type == typeof(Identity))
            {
                classified.Add(new HandlerParameter(
                    HandlerParameterKind.Identity, type, parameter.Name ?? "identity", parameter.IsOptional));
                continue;
            }

            if (parameter.IsOut || type.IsByRef)
            {
                throw new BootException(
                    $"{where} binds {controller.Name}.{method.Name}, whose parameter "
                    + $"'{parameter.Name}' is ref or out. A handler's parameters are filled by the kernel "
                    + "and cannot be passed by reference.");
            }

            if (payloadParameter is not null)
            {
                throw new BootException(
                    $"{where} binds {controller.Name}.{method.Name}, which declares two payload "
                    + $"parameters ('{payloadParameter}' and '{parameter.Name}').\n"
                    + "An action carries ONE payload object. Combine them into a single input type — which "
                    + "is also what lets the caller see, at the dispatch site, exactly what the action "
                    + "needs.");
            }

            payloadParameter = parameter.Name;

            classified.Add(new HandlerParameter(
                HandlerParameterKind.Payload, type, parameter.Name ?? "payload", parameter.IsOptional));
        }

        return classified;
    }

    private static string Describe(Type type)
    {
        if (!type.IsGenericType)
        {
            return type.Name;
        }

        var name = type.Name;
        var tick = name.IndexOf('`', StringComparison.Ordinal);

        if (tick > 0)
        {
            name = name[..tick];
        }

        return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(Describe))}>";
    }
}
