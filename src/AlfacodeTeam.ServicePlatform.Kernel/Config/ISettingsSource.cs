using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AlfacodeTeam.ServicePlatform.Config;

/// <summary>
/// Somewhere declared settings can be read from.
/// </summary>
/// <remarks>
/// Flat and string-typed, because that is what every real source natively is: an
/// environment block, a <c>.env</c> file, a registry key. Typing happens once, in
/// <c>ConfigRepository</c>, against the type the module DECLARED — so a value is
/// validated where the declaration is known rather than wherever it is read.
/// </remarks>
public interface ISettingsSource
{
    /// <summary>Read a raw value. <c>false</c> when the key is absent.</summary>
    bool TryGet(string key, out string? value);

    /// <summary>Every key this source can supply. For diagnostics.</summary>
    IReadOnlyCollection<string> Keys { get; }

    /// <summary>Where these values came from, for error messages.</summary>
    string Description { get; }
}

/// <summary>The process environment.</summary>
public sealed class EnvironmentSettingsSource : ISettingsSource
{
    public bool TryGet(string key, out string? value)
    {
        value = Environment.GetEnvironmentVariable(key);
        return value is not null;
    }

    public IReadOnlyCollection<string> Keys =>
        Environment.GetEnvironmentVariables().Keys.Cast<object>().Select(static k => k.ToString()!).ToArray();

    public string Description => "the process environment";
}

/// <summary>Settings supplied directly. The source a test uses.</summary>
public sealed class DictionarySettingsSource : ISettingsSource
{
    private readonly Dictionary<string, string?> _values;

    public DictionarySettingsSource(
        IReadOnlyDictionary<string, string?> values,
        string description = "supplied settings")
    {
        ArgumentNullException.ThrowIfNull(values);
        _values = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
        Description = description;
    }

    public bool TryGet(string key, out string? value) => _values.TryGetValue(key, out value);

    public IReadOnlyCollection<string> Keys => _values.Keys;

    public string Description { get; }
}

/// <summary>
/// A <c>.env</c>-style file: one <c>KEY=value</c> per line.
/// </summary>
/// <remarks>
/// Supports <c>#</c> comments, blank lines, optional <c>export </c> prefixes, and
/// single or double quoting (which is how a value with spaces or a trailing
/// <c>#</c> is written). A missing file is NOT an error: a developer has one, an
/// installed application usually does not, and both must start.
/// </remarks>
public sealed class DotEnvSettingsSource : ISettingsSource
{
    private readonly Dictionary<string, string?> _values;

    public DotEnvSettingsSource(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        Path = path;
        _values = File.Exists(path)
            ? Parse(File.ReadAllLines(path))
            : new Dictionary<string, string?>(0, StringComparer.OrdinalIgnoreCase);
        Exists = File.Exists(path);
    }

    /// <summary>The file this source read.</summary>
    public string Path { get; }

    /// <summary>Was the file actually there?</summary>
    public bool Exists { get; }

    public bool TryGet(string key, out string? value) => _values.TryGetValue(key, out value);

    public IReadOnlyCollection<string> Keys => _values.Keys;

    public string Description => Exists ? $"the file {Path}" : $"{Path} (not present)";

    private static Dictionary<string, string?> Parse(IReadOnlyList<string> lines)
    {
        var values = new Dictionary<string, string?>(lines.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var raw in lines)
        {
            var line = raw.Trim();

            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line["export ".Length..].TrimStart();
            }

            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();

            if (value.Length >= 2
                && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            {
                // Quoted: take it verbatim, minus the quotes. A '#' inside quotes
                // is part of the value, which is the whole reason to quote.
                value = value[1..^1];
            }
            else
            {
                // Unquoted: an inline comment ends the value.
                var comment = value.IndexOf(" #", StringComparison.Ordinal);
                if (comment >= 0)
                {
                    value = value[..comment].TrimEnd();
                }
            }

            values[key] = value;
        }

        return values;
    }
}

/// <summary>
/// Several sources, consulted in order. The FIRST to supply a key wins.
/// </summary>
/// <remarks>
/// <para>
/// PRECEDENCE IS EXPLICIT, AND THE ORDER IS THE CALLER'S. There is no hidden
/// default, because a wrong guess here is close to undebuggable: the value is
/// plainly set in the place you are looking at, and plainly not the value the
/// application is using.
/// </para>
/// <para>
/// The recommended order, which <c>Kernel.WithSettingsFile</c> applies, puts the
/// PROCESS ENVIRONMENT FIRST and the file second:
/// </para>
/// <code>
/// new ChainedSettingsSource(
///     new EnvironmentSettingsSource(),        // wins
///     new DotEnvSettingsSource(".env.local"),
///     new DotEnvSettingsSource(".env"));      // loses
/// </code>
/// <para>
/// The PHP kernel's deployments learned this the hard way in the other order:
/// prefixing a command with a variable appeared to do nothing, because the
/// committed <c>.env</c> silently outranked it, and the only workaround was to
/// remember to edit a second file. Environment-first means
/// <c>MY_SETTING=x myapp.exe</c> does what it looks like it does, every time.
/// </para>
/// </remarks>
public sealed class ChainedSettingsSource : ISettingsSource
{
    private readonly ISettingsSource[] _sources;

    public ChainedSettingsSource(params ISettingsSource[] sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _sources = sources.Where(static s => s is not null).ToArray();
    }

    public bool TryGet(string key, out string? value)
    {
        foreach (var source in _sources)
        {
            if (source.TryGet(key, out value))
            {
                return true;
            }
        }

        value = null;
        return false;
    }

    public IReadOnlyCollection<string> Keys =>
        _sources.SelectMany(static s => s.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public string Description => string.Join(", then ", _sources.Select(static s => s.Description));

    /// <summary>
    /// Which source supplied a key, for a diagnostic that answers "where did this
    /// value come from".
    /// </summary>
    public string? SourceOf(string key)
    {
        foreach (var source in _sources)
        {
            if (source.TryGet(key, out _))
            {
                return source.Description;
            }
        }

        return null;
    }
}
