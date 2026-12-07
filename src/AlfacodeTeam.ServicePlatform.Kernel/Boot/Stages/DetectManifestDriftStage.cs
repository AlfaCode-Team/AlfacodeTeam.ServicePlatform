using System;
using System.Collections.Generic;
using System.Linq;
using AlfacodeTeam.ServicePlatform.Contracts;
using AlfacodeTeam.ServicePlatform.Exceptions;

namespace AlfacodeTeam.ServicePlatform.Boot.Stages;

/// <summary>
/// Checks that each module's <c>IModule</c> properties agree with its
/// <c>module.json</c>.
/// </summary>
/// <remarks>
/// <para>
/// THIS STAGE HAS NO COUNTERPART IN THE PHP KERNEL, and it exists because of
/// something that kernel documents but does not enforce. Its
/// <c>ModuleContract::requires()</c> carries the instruction that the method
/// "must MIRROR module.json" and that the manifest "is the single source of truth
/// the kernel reads; this method is documentation". Nothing verifies it.
/// </para>
/// <para>
/// So the two can drift, and when they do the manifest wins silently. A developer
/// adds a dependency to <c>Requires</c> in the provider, resolves a contract from
/// it, and gets an unbound-contract failure — pointing at the container, while the
/// actual fault is a JSON file they did not open. That is precisely the shape of
/// defect the project's own verification rule is written about: a coherent and
/// false belief about something the code calls, invisible to every static check.
/// </para>
/// <para>
/// Here the two are compared and the boot fails with both values. The cost is
/// instantiating each provider at startup, which is why a provider is required to
/// have a trivial parameterless constructor and do no work.
/// </para>
/// <para>
/// <c>Exposes</c> is compared by TYPE NAME, accepting either the simple or the
/// full name in the manifest, because a JSON file cannot hold a <c>Type</c> and
/// demanding a fully-qualified name there would make every namespace rename a
/// manifest edit for no benefit.
/// </para>
/// </remarks>
public sealed class DetectManifestDriftStage : IBootStage
{
    /// <inheritdoc />
    public string Name => "detect-manifest-drift";

    /// <inheritdoc />
    public void Run(BootContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var problems = new List<string>();

        foreach (var moduleType in context.ModuleTypes)
        {
            var manifest = context.ManifestFor(moduleType);

            IModule provider;
            try
            {
                provider = (IModule)Activator.CreateInstance(moduleType)!;
            }
            catch (Exception e)
            {
                throw new BootException(
                    $"Could not construct the module provider {moduleType.FullName}: {e.Message}\n"
                    + "A module provider must have a public parameterless constructor and must do no "
                    + "work in it. It is constructed once at startup to compare its declarations against "
                    + "its module.json, and once per process to register bindings.",
                    innerException: e);
            }

            if (!string.Equals(provider.Solves, manifest.Solves, StringComparison.Ordinal))
            {
                problems.Add(
                    $"{moduleType.Name}.Solves is \"{provider.Solves}\" but {manifest.Source} says "
                    + $"\"{manifest.Solves}\"");
            }

            CompareSets(
                problems,
                moduleType.Name,
                manifest.Source,
                "Requires",
                provider.Requires,
                manifest.Requires);

            CompareSets(
                problems,
                moduleType.Name,
                manifest.Source,
                "Exposes",
                provider.Exposes.Select(static t => t.Name).ToArray(),
                manifest.Exposes.Select(Simplify).ToArray());
        }

        if (problems.Count == 0)
        {
            return;
        }

        throw new BootException(
            "A module's declarations in code disagree with its module.json:\n  "
            + string.Join("\n  ", problems)
            + "\n\nThe manifest is what the kernel reads, so where these disagree the code is "
            + "documentation that lies — and the failure it produces points at the container rather "
            + "than at the file. Make them match.");
    }

    private static void CompareSets(
        List<string> problems,
        string moduleName,
        string source,
        string member,
        IReadOnlyList<string> inCode,
        IReadOnlyList<string> inManifest)
    {
        var code = new HashSet<string>(inCode, StringComparer.Ordinal);
        var json = new HashSet<string>(inManifest, StringComparer.Ordinal);

        var onlyInCode = code.Except(json).OrderBy(static e => e, StringComparer.Ordinal).ToArray();
        var onlyInJson = json.Except(code).OrderBy(static e => e, StringComparer.Ordinal).ToArray();

        if (onlyInCode.Length > 0)
        {
            problems.Add(
                $"{moduleName}.{member} lists {string.Join(", ", onlyInCode)}, which {source} does not");
        }

        if (onlyInJson.Length > 0)
        {
            problems.Add(
                $"{source} lists {member.ToLowerInvariant()} {string.Join(", ", onlyInJson)}, which "
                + $"{moduleName}.{member} does not");
        }
    }

    /// <summary>
    /// The simple name of a possibly-qualified type name from the manifest, so
    /// <c>"Invoices.Api.IInvoiceService"</c> and <c>"IInvoiceService"</c> compare
    /// equal.
    /// </summary>
    private static string Simplify(string typeName)
    {
        var cut = typeName.LastIndexOf('.');
        return cut < 0 ? typeName : typeName[(cut + 1)..];
    }
}
