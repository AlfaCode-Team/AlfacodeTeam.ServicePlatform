using System;
using System.Collections.Generic;
using System.Linq;
using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Manifest;

namespace AlfacodeTeam.ServicePlatform.Boot.Stages;

/// <summary>
/// Reads every module's declared settings, checks each one is present and
/// well-typed, and resolves the final value.
/// </summary>
/// <remarks>
/// <para>
/// FIRST STAGE, AND IT REPORTS EVERYTHING AT ONCE. A fresh install is typically
/// missing several settings, and finding them one build at a time is the slowest
/// possible way to configure an application.
/// </para>
/// <para>
/// AN EMPTY VALUE COUNTS AS MISSING. <c>KEY=</c> is not a value — it is a key
/// somebody meant to fill in. Treating it as the string <c>""</c> is how a
/// required secret passes validation and then fails at the point of use, and how
/// an optional setting silently beats the module's own fallback.
/// </para>
/// </remarks>
public sealed class ValidateConfigStage : IBootStage
{
    /// <inheritdoc />
    public string Name => "validate-config";

    /// <inheritdoc />
    public void Run(BootContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var missing = new List<string>();
        var invalid = new List<string>();
        var ambiguous = new List<string>();

        // ── Pass 1: collect every declaration of every key ───────────────────
        //
        // TWO PASSES, NOT ONE, and the reason is a bug the single-pass version
        // had. Resolving each key as it was first encountered and skipping later
        // declarations of it made the OUTCOME depend on module registration
        // order: if module A declared KEY required-with-no-default and module B
        // declared the same KEY with a default, registering A first failed the
        // boot and registering B first did not. Same application, same manifests,
        // different result from reordering one line in the bootstrap.
        //
        // Collecting first means a key is decided once, from everything declared
        // about it.
        var declarations = new Dictionary<string, List<(string Module, ConfigDeclaration Declaration)>>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var moduleType in context.ModuleTypes)
        {
            var manifest = context.ManifestFor(moduleType);

            foreach (var declaration in manifest.Config)
            {
                if (!declarations.TryGetValue(declaration.Key, out var forKey))
                {
                    forKey = new List<(string, ConfigDeclaration)>(1);
                    declarations[declaration.Key] = forKey;
                }

                forKey.Add((manifest.Name, declaration));
            }
        }

        // ── Pass 2: merge, then resolve ──────────────────────────────────────
        foreach (var (key, forKey) in declarations)
        {
            // TWO MODULES SHARING A SETTING IS FINE AND COMMON — a database path,
            // a log level. Two modules disagreeing about what it MEANS is not.
            var distinctDefaults = forKey
                .Where(static d => d.Declaration.Default is not null)
                .Select(static d => d.Declaration.Default!)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            if (distinctDefaults.Length > 1)
            {
                ambiguous.Add(
                    $"{key} is defaulted to "
                    + string.Join(" and ", forKey
                        .Where(static d => d.Declaration.Default is not null)
                        .Select(static d => $"\"{d.Declaration.Default}\" by [{d.Module}]")));
                continue;
            }

            var distinctTypes = forKey
                .Select(static d => d.Declaration.Type)
                .Distinct()
                .ToArray();

            if (distinctTypes.Length > 1)
            {
                ambiguous.Add(
                    $"{key} is declared as "
                    + string.Join(" and ", forKey
                        .Select(static d => $"{d.Declaration.Type.ToString().ToLowerInvariant()} by [{d.Module}]"))
                    + " — the same setting cannot be two types");
                continue;
            }

            // REQUIRED IF ANY MODULE REQUIRES IT. The conservative merge: a module
            // that cannot start without the value is not overruled by one that can.
            var required = forKey.Any(static d => d.Declaration.Required);
            var declaredDefault = distinctDefaults.Length == 1 ? distinctDefaults[0] : null;
            var type = distinctTypes[0];
            var requiredBy = forKey.Where(static d => d.Declaration.Required).Select(static d => d.Module);
            var declaredBy = string.Join(", ", forKey.Select(static d => d.Module).Distinct(StringComparer.Ordinal));

            var supplied = context.Settings.TryGet(key, out var raw) ? raw : null;

            if (string.IsNullOrEmpty(supplied))
            {
                if (declaredDefault is not null)
                {
                    context.Resolved[key] = declaredDefault;
                    continue;
                }

                if (required)
                {
                    missing.Add($"{key} (required by {string.Join(", ", requiredBy)})");
                }

                // Optional with no default: left ABSENT, not empty. The module
                // sees "no value" and applies its own internal fallback, which an
                // empty string would have overridden.
                continue;
            }

            // Validated against the MERGED type, using any declaration of that
            // type — they are all equal by the check above.
            var validator = forKey.First(d => d.Declaration.Type == type).Declaration;

            if (!validator.IsValid(supplied))
            {
                invalid.Add(
                    $"{key} = \"{supplied}\" is not a valid {type.ToString().ToLowerInvariant()} "
                    + $"(declared by {declaredBy})");
                continue;
            }

            context.Resolved[key] = supplied;
        }

        if (missing.Count == 0 && invalid.Count == 0 && ambiguous.Count == 0)
        {
            return;
        }

        var message = new System.Text.StringBuilder(512);
        message.AppendLine("Configuration is not valid, so the application will not start.");

        if (missing.Count > 0)
        {
            message.AppendLine().AppendLine("  Missing (required, and no default declared):");
            foreach (var entry in missing.OrderBy(static e => e, StringComparer.Ordinal))
            {
                message.Append("    - ").AppendLine(entry);
            }
        }

        if (invalid.Count > 0)
        {
            message.AppendLine().AppendLine("  Present but wrongly typed:");
            foreach (var entry in invalid.OrderBy(static e => e, StringComparer.Ordinal))
            {
                message.Append("    - ").AppendLine(entry);
            }
        }

        if (ambiguous.Count > 0)
        {
            message.AppendLine().AppendLine("  Declared by two modules that disagree about it:");
            foreach (var entry in ambiguous.OrderBy(static e => e, StringComparer.Ordinal))
            {
                message.Append("    - ").AppendLine(entry);
            }

            message.AppendLine(
                "    Make the modules agree, or give the two settings different keys. Sharing a key is "
                + "fine; disagreeing about its default or its type means one module would run on a value "
                + "its author never chose and cannot see in their own manifest.");
        }

        message
            .AppendLine()
            .Append("  Settings were read from: ")
            .AppendLine(context.Settings.Description);

        throw new BootException(message.ToString());
    }
}
