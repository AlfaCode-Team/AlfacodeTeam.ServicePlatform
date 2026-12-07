using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using AlfacodeTeam.ServicePlatform.Exceptions;

namespace AlfacodeTeam.ServicePlatform.Manifest;

/// <summary>
/// Finds, parses and caches each module's <c>module.json</c>.
/// </summary>
/// <remarks>
/// <para>
/// One reader is shared across every boot stage, so each manifest is read and
/// parsed ONCE however many stages consult it.
/// </para>
/// <para>
/// PARSED BY HAND, not by a serializer. <c>JsonSerializer</c> would be fewer
/// lines and would report <c>The JSON value could not be converted to
/// System.String[]</c> with a byte offset. A manifest is edited by a person, and
/// the failure it produces is read by that person — so every message below names
/// the module, the key and what to write instead. The kernel's own position is
/// that a boot failure's job is to say what to change; a serializer cannot do
/// that, because it does not know what a <c>solves</c> domain is.
/// </para>
/// </remarks>
public sealed class ManifestReader
{
    private readonly ConcurrentDictionary<Type, ModuleManifest> _cache = new();
    private readonly List<string> _sources = new();

    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        // Comments are allowed. A manifest is configuration a person maintains,
        // and the one in front of a tricky `requires` entry is worth more than
        // strict-JSON purity.
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Every manifest this reader has read, in first-seen order.</summary>
    public IReadOnlyList<string> Sources
    {
        get
        {
            lock (_sources)
            {
                return _sources.ToArray();
            }
        }
    }

    /// <summary>
    /// Read a module's manifest.
    /// </summary>
    /// <exception cref="BootException">
    /// The manifest is missing, is not valid JSON, or omits a required key.
    /// </exception>
    public ModuleManifest Read(Type moduleType)
    {
        ArgumentNullException.ThrowIfNull(moduleType);

        return _cache.TryGetValue(moduleType, out var cached)
            ? cached
            : ReadUncached(moduleType);
    }

    private ModuleManifest ReadUncached(Type moduleType)
    {
        var (resourceName, json) = LoadJson(moduleType);

        lock (_sources)
        {
            if (!_sources.Contains(resourceName))
            {
                _sources.Add(resourceName);
            }
        }

        var manifest = Parse(json, moduleType, resourceName);
        _cache[moduleType] = manifest;
        return manifest;
    }

    // ── Discovery ────────────────────────────────────────────────────────────

    private static (string ResourceName, string Json) LoadJson(Type moduleType)
    {
        var assembly = moduleType.Assembly;
        var resourceName = ResolveResourceName(moduleType, assembly);

        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new BootException(
                $"module.json resource [{resourceName}] is declared for {moduleType.FullName} but the "
                + $"assembly {assembly.GetName().Name} does not contain it.\n"
                + Candidates(assembly));

        using var reader = new StreamReader(stream);
        return (resourceName, reader.ReadToEnd());
    }

    private static string ResolveResourceName(Type moduleType, Assembly assembly)
    {
        // 1. An explicit attribute always wins — the escape hatch for an assembly
        //    carrying several modules, which is the one case convention cannot
        //    resolve.
        var attribute = moduleType.GetCustomAttribute<ModuleManifestResourceAttribute>();
        if (attribute is not null)
        {
            return attribute.ResourceName;
        }

        var names = assembly.GetManifestResourceNames();

        // 2. The recommended declaration: <LogicalName>module.json</LogicalName>.
        if (names.Contains("module.json", StringComparer.Ordinal))
        {
            return "module.json";
        }

        // 3. MSBuild's default naming, which is {RootNamespace}.{Folder}.module.json.
        //    Try the module type's own namespace first, then each shorter prefix of
        //    it — which is what "the module.json next to the Provider" becomes once
        //    the Provider is in an assembly.
        var ns = moduleType.Namespace ?? string.Empty;
        while (ns.Length > 0)
        {
            var candidate = ns + ".module.json";
            if (names.Contains(candidate, StringComparer.Ordinal))
            {
                return candidate;
            }

            var cut = ns.LastIndexOf('.');
            ns = cut < 0 ? string.Empty : ns[..cut];
        }

        // 4. Exactly one manifest in the assembly, wherever it sits.
        var manifests = names
            .Where(static n => n.EndsWith("module.json", StringComparison.Ordinal))
            .ToArray();

        if (manifests.Length == 1)
        {
            return manifests[0];
        }

        if (manifests.Length == 0)
        {
            throw new BootException(
                $"No module.json found for {moduleType.FullName}.\n"
                + $"The assembly {assembly.GetName().Name} embeds no resource whose name ends in "
                + "'module.json'.\n"
                + "Add this to the module's .csproj:\n"
                + "  <ItemGroup>\n"
                + "    <EmbeddedResource Include=\"module.json\">\n"
                + "      <LogicalName>module.json</LogicalName>\n"
                + "    </EmbeddedResource>\n"
                + "  </ItemGroup>\n"
                + Candidates(assembly));
        }

        // AMBIGUOUS, AND THAT IS REPORTED RATHER THAN GUESSED. Picking one of
        // several manifests by some tie-break would wire a module to another
        // module's declaration — it would boot, and the dependency graph would be
        // quietly wrong.
        throw new BootException(
            $"{moduleType.FullName} has {manifests.Length} candidate manifests and no way to choose:\n"
            + "  " + string.Join("\n  ", manifests) + "\n"
            + "Name the right one explicitly on the module class:\n"
            + $"  [ModuleManifestResource(\"{manifests[0]}\")]");
    }

    private static string Candidates(Assembly assembly)
    {
        var names = assembly.GetManifestResourceNames();

        return names.Length == 0
            ? "The assembly embeds no resources at all. Check that the EmbeddedResource item is inside an "
              + "<ItemGroup> and that the file is present at build time."
            : "Embedded resources in that assembly:\n  " + string.Join("\n  ", names);
    }

    // ── Parsing ──────────────────────────────────────────────────────────────

    private static ModuleManifest Parse(string json, Type moduleType, string source)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, ParseOptions);
        }
        catch (JsonException e)
        {
            throw new BootException(
                $"module.json for {moduleType.FullName} is not valid JSON ({source}): {e.Message}",
                innerException: e);
        }

        using (document)
        {
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new BootException(
                    $"module.json for {moduleType.FullName} must be a JSON object, but its top level is "
                    + $"{root.ValueKind}. ({source})");
            }

            var where = $"{moduleType.Name} ({source})";

            var name = ReadString(root, "name", where)
                ?? throw Missing("name", where, "\"name\": \"invoice\"");

            var solves = ReadString(root, "solves", where)
                ?? throw Missing(
                    "solves",
                    where,
                    "\"solves\": \"invoice.generation\"\n"
                    + "Every module owns exactly one domain, and it is what other modules name in their "
                    + "requires[].");

            return new ModuleManifest
            {
                Name = name,
                Solves = solves,
                Version = ReadString(root, "version", where) ?? "0.0.0",
                Requires = ReadStringList(root, "requires", where),
                Exposes = ReadStringList(root, "exposes", where),
                Emits = ReadStringList(root, "emits", where),
                Ports = ReadStringList(root, "ports", where),
                ActionPrefix = ReadString(root, "actionPrefix", where) ?? string.Empty,
                ActionFilters = ReadStringList(root, "actionFilters", where),
                ActionRequires = ReadStringList(root, "actionRequires", where),
                Actions = ReadActions(root, "actions", where),
                Groups = ReadGroups(root, "groups", where, depth: 0),
                Config = ReadConfig(root, where),
                Source = source,
            };
        }
    }

    private static BootException Missing(string key, string where, string example) =>
        new($"module.json for {where} is missing the required key \"{key}\".\nExpected something like:\n  {example}");

    private static string? ReadString(JsonElement parent, string key, string where)
    {
        if (!parent.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new BootException(
                $"module.json for {where}: \"{key}\" must be a string, but it is {value.ValueKind}.");
        }

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static IReadOnlyList<string> ReadStringList(JsonElement parent, string key, string where)
    {
        if (!parent.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return Array.Empty<string>();
        }

        // A single string where a list is expected is accepted, because
        // "filters": "auth" is what everyone writes the first time and rejecting
        // it teaches nothing.
        if (value.ValueKind == JsonValueKind.String)
        {
            var single = value.GetString();
            return string.IsNullOrWhiteSpace(single) ? Array.Empty<string>() : new[] { single };
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new BootException(
                $"module.json for {where}: \"{key}\" must be an array of strings (or a single string), "
                + $"but it is {value.ValueKind}.");
        }

        var items = new List<string>(value.GetArrayLength());
        foreach (var element in value.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                throw new BootException(
                    $"module.json for {where}: every entry of \"{key}\" must be a string, but one is "
                    + $"{element.ValueKind}.");
            }

            var text = element.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                items.Add(text);
            }
        }

        return items;
    }

    private static bool ReadBool(JsonElement parent, string key, string where, bool fallback)
    {
        if (!parent.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return fallback;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new BootException(
                $"module.json for {where}: \"{key}\" must be true or false, but it is {value.ValueKind}."),
        };
    }

    private static IReadOnlyList<ActionDeclaration> ReadActions(JsonElement parent, string key, string where)
    {
        if (!parent.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return Array.Empty<ActionDeclaration>();
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new BootException(
                $"module.json for {where}: \"{key}\" must be an array of action objects, but it is "
                + $"{value.ValueKind}.");
        }

        var actions = new List<ActionDeclaration>(value.GetArrayLength());
        var index = 0;

        foreach (var element in value.EnumerateArray())
        {
            var position = $"{where}, {key}[{index++}]";

            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new BootException(
                    $"module.json for {position}: each action must be an object, but this one is "
                    + $"{element.ValueKind}.");
            }

            var name = ReadString(element, "name", position)
                ?? throw Missing(
                    "name",
                    position,
                    "{ \"name\": \"invoice.create\", \"handler\": \"InvoiceController@Create\" }");

            var handler = ReadString(element, "handler", position)
                ?? throw Missing(
                    "handler",
                    position,
                    "\"handler\": \"InvoiceController@Create\"  (exactly one '@')");

            actions.Add(new ActionDeclaration
            {
                Name = name,
                Handler = handler,
                Filters = ReadStringList(element, "filters", position),
                Requires = ReadStringList(element, "requires", position),
                Description = ReadString(element, "description", position) ?? string.Empty,
            });
        }

        return actions;
    }

    private static IReadOnlyList<ActionGroupDeclaration> ReadGroups(
        JsonElement parent,
        string key,
        string where,
        int depth)
    {
        const int MaxDepth = 8;

        if (!parent.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return Array.Empty<ActionGroupDeclaration>();
        }

        if (depth > MaxDepth)
        {
            throw new BootException(
                $"module.json for {where}: action groups are nested more than {MaxDepth} deep. "
                + "That is almost certainly a mistake, and it makes the effective name of an action "
                + "impossible to read off the file.");
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new BootException(
                $"module.json for {where}: \"{key}\" must be an array of group objects, but it is "
                + $"{value.ValueKind}.");
        }

        var groups = new List<ActionGroupDeclaration>(value.GetArrayLength());
        var index = 0;

        foreach (var element in value.EnumerateArray())
        {
            var position = $"{where}, {key}[{index++}]";

            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new BootException(
                    $"module.json for {position}: each group must be an object, but this one is "
                    + $"{element.ValueKind}.");
            }

            groups.Add(new ActionGroupDeclaration
            {
                Name = ReadString(element, "name", position) ?? string.Empty,
                Filters = ReadStringList(element, "filters", position),
                Requires = ReadStringList(element, "requires", position),
                Actions = ReadActions(element, "actions", position),
                Groups = ReadGroups(element, "groups", position, depth + 1),
            });
        }

        return groups;
    }

    private static IReadOnlyList<ConfigDeclaration> ReadConfig(JsonElement root, string where)
    {
        if (!root.TryGetProperty("config", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return Array.Empty<ConfigDeclaration>();
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new BootException(
                $"module.json for {where}: \"config\" must be an array, but it is {value.ValueKind}.\n"
                + "Each entry is either a bare key — \"INVOICE_CURRENCY\" — or an object:\n"
                + "  { \"key\": \"INVOICE_TAX_RATE\", \"type\": \"float\", \"required\": false, "
                + "\"default\": \"0.18\" }");
        }

        var declarations = new List<ConfigDeclaration>(value.GetArrayLength());
        var index = 0;

        foreach (var element in value.EnumerateArray())
        {
            var position = $"{where}, config[{index++}]";

            // The bare-string form: required, string-typed, no default.
            if (element.ValueKind == JsonValueKind.String)
            {
                var key = element.GetString();
                if (!string.IsNullOrWhiteSpace(key))
                {
                    declarations.Add(new ConfigDeclaration { Key = key });
                }

                continue;
            }

            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new BootException(
                    $"module.json for {position}: a config entry must be a string or an object, but this "
                    + $"one is {element.ValueKind}.");
            }

            var declaredKey = ReadString(element, "key", position)
                ?? throw Missing("key", position, "{ \"key\": \"INVOICE_CURRENCY\" }");

            declarations.Add(new ConfigDeclaration
            {
                Key = declaredKey,
                Type = ReadConfigType(element, position),
                Required = ReadBool(element, "required", position, fallback: true),
                Default = ReadDefault(element, position),
                Description = ReadString(element, "description", position) ?? string.Empty,
            });
        }

        return declarations;
    }

    private static ConfigValueType ReadConfigType(JsonElement element, string position)
    {
        var declared = ReadString(element, "type", position);

        if (declared is null)
        {
            return ConfigValueType.String;
        }

        return declared.ToLowerInvariant() switch
        {
            "string" => ConfigValueType.String,
            "int" or "integer" => ConfigValueType.Integer,
            "float" or "double" or "decimal" => ConfigValueType.Float,
            "bool" or "boolean" => ConfigValueType.Boolean,
            "path" or "dir" or "directory" or "file" => ConfigValueType.Path,
            _ => throw new BootException(
                $"module.json for {position}: unknown config type \"{declared}\".\n"
                + "Valid types: string, integer, float, boolean, path."),
        };
    }

    /// <summary>
    /// The declared default, normalised to text.
    /// </summary>
    /// <remarks>
    /// JSON lets a default be written as <c>0.18</c>, <c>true</c> or
    /// <c>"0.18"</c>, and all three mean the same thing to a settings file, which
    /// is text. Normalising here means a module author need not care which they
    /// wrote — and a <c>bool</c> default becomes <c>"true"</c>, not
    /// <c>"True"</c>, so it round-trips through the validator above.
    /// </remarks>
    private static string? ReadDefault(JsonElement element, string position)
    {
        if (!element.TryGetProperty("default", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => throw new BootException(
                $"module.json for {position}: \"default\" must be a string, number or boolean, but it is "
                + $"{value.ValueKind}."),
        };
    }
}
