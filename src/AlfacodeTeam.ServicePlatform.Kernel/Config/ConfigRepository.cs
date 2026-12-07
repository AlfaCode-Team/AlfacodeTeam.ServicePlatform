using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace AlfacodeTeam.ServicePlatform.Config;

/// <summary>
/// The compiled configuration, read-only.
/// </summary>
/// <remarks>
/// <para>
/// DELIBERATELY IMMUTABLE. There is no setter. Configuration is decided at boot
/// and read thereafter.
/// </para>
/// <para>
/// The PHP kernel explains why from experience: its predecessor's config
/// repository was mutable and globally reachable, so any request could
/// reconfigure the process — invisible coupling, and genuinely unsafe when
/// requests shared a worker. A desktop application is the extreme version of that
/// worker: ONE process, running all day, with every window able to reach the same
/// object. A mutable configuration there means the setting one screen changed at
/// 10am is still changed for every other screen at 4pm, and nothing records who
/// changed it.
/// </para>
/// <para>
/// If something must change while the application runs, it is not configuration.
/// A user's preference is <c>ISettingsPort</c>; per-action state belongs on the
/// action request or in its container.
/// </para>
/// </remarks>
public sealed class ConfigRepository
{
    // Held as the concrete Dictionary, not IReadOnlyDictionary: its Keys is a
    // KeyCollection (so the Keys property below needs no copy), and TryGetValue
    // resolves without an interface dispatch on a path every Get() takes.
    private readonly Dictionary<string, string> _values;
    private readonly ConcurrentDictionary<string, object?> _parsed = new(StringComparer.OrdinalIgnoreCase);

    public ConfigRepository(IReadOnlyDictionary<string, string>? values = null)
    {
        _values = values is null
            ? new Dictionary<string, string>(0, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>An empty configuration, for tests and for a kernel that has not compiled yet.</summary>
    public static ConfigRepository Empty { get; } = new();

    /// <summary>Every key, for a diagnostics screen.</summary>
    public IReadOnlyCollection<string> Keys => _values.Keys;

    /// <summary>Is the key present?</summary>
    public bool Has(string key) => _values.ContainsKey(key);

    /// <summary>The raw string value, or <paramref name="fallback"/>.</summary>
    public string Get(string key, string fallback = "") =>
        _values.TryGetValue(key, out var value) ? value : fallback;

    /// <summary>
    /// The value as <typeparamref name="T"/>, or <paramref name="fallback"/> when
    /// absent.
    /// </summary>
    /// <remarks>
    /// Parsed values are memoised, because the same keys are read over and over —
    /// a timeout checked on each retry, a feature flag checked on each render.
    /// </remarks>
    /// <exception cref="FormatException">
    /// The value is present but cannot be read as <typeparamref name="T"/>. This
    /// throws rather than quietly returning the fallback: a mistyped timeout that
    /// silently becomes the default is a setting that appears to be ignored, and
    /// the boot stage that validates declared types exists to stop exactly that
    /// reaching here.
    /// </exception>
    public T? Value<T>(string key, T? fallback = default)
    {
        if (!_values.TryGetValue(key, out var raw))
        {
            return fallback;
        }

        var cacheKey = typeof(T).FullName + "|" + key;

        if (_parsed.TryGetValue(cacheKey, out var cached))
        {
            return (T?)cached;
        }

        var parsed = (T?)Convert(raw, typeof(T), key);
        _parsed[cacheKey] = parsed;
        return parsed;
    }

    /// <summary>The value as a bool. Accepts true/false, 1/0, yes/no, on/off.</summary>
    public bool Bool(string key, bool fallback = false) => Value(key, fallback);

    /// <summary>The value as an int.</summary>
    public int Int(string key, int fallback = 0) => Value(key, fallback);

    /// <summary>The value as a double.</summary>
    public double Double(string key, double fallback = 0) => Value(key, fallback);

    /// <summary>
    /// The value as a <see cref="TimeSpan"/>, read as a number of SECONDS.
    /// </summary>
    /// <remarks>
    /// Seconds, because that is what a settings file holds and what the PHP
    /// kernel's lifetimes are expressed in — its CSRF layer documents
    /// <c>lifetime: 43200</c> as seconds specifically because the unit being
    /// ambiguous is how a twelve-hour token becomes a twelve-minute one. A
    /// <c>TimeSpan</c>-shaped string (<c>00:05:00</c>) is also accepted.
    /// </remarks>
    public TimeSpan Seconds(string key, TimeSpan fallback = default)
    {
        if (!_values.TryGetValue(key, out var raw) || raw.Length == 0)
        {
            return fallback;
        }

        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            return TimeSpan.FromSeconds(seconds);
        }

        if (TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var span))
        {
            return span;
        }

        throw new FormatException(
            $"Configuration key [{key}] has value \"{raw}\", which is neither a number of seconds nor a "
            + "TimeSpan like 00:05:00.");
    }

    /// <summary>
    /// Every key under a dotted prefix, with the prefix stripped.
    /// </summary>
    /// <remarks>
    /// Lets a module read its own group — <c>Section("mail")</c> returns
    /// <c>from</c>, <c>host</c>, <c>port</c> — without knowing where in the file
    /// they were declared.
    /// </remarks>
    public IReadOnlyDictionary<string, string> Section(string prefix)
    {
        ArgumentException.ThrowIfNullOrEmpty(prefix);

        var withDot = prefix.EndsWith('.') ? prefix : prefix + ".";
        var section = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pair in _values)
        {
            if (pair.Key.StartsWith(withDot, StringComparison.OrdinalIgnoreCase))
            {
                section[pair.Key[withDot.Length..]] = pair.Value;
            }
        }

        return section;
    }

    /// <summary>Every key and value, for a diagnostics screen.</summary>
    public IReadOnlyDictionary<string, string> All() =>
        _values.ToDictionary(static p => p.Key, static p => p.Value, StringComparer.OrdinalIgnoreCase);

    private static object? Convert(string raw, Type target, string key)
    {
        var underlying = Nullable.GetUnderlyingType(target) ?? target;

        if (underlying == typeof(string))
        {
            return raw;
        }

        if (raw.Length == 0)
        {
            // An empty string is not a number, a bool or an enum. Returning the
            // type default here would make `KEY=` mean "the default", which the
            // module.json rules are explicit it must NOT: an empty value is a
            // VALUE, and it would beat the module's own fallback.
            throw new FormatException(
                $"Configuration key [{key}] is present but empty, and {underlying.Name} has no reading "
                + "of an empty value. Either give it a real value or remove the key so the module's own "
                + "default applies — those are different things, and an empty string is the first one.");
        }

        try
        {
            if (underlying == typeof(bool))
            {
                return raw.Trim().ToLowerInvariant() switch
                {
                    "true" or "1" or "yes" or "on" => true,
                    "false" or "0" or "no" or "off" => false,
                    _ => throw new FormatException(
                        $"Configuration key [{key}] has value \"{raw}\", which is not a boolean. "
                        + "Use true/false, 1/0, yes/no or on/off."),
                };
            }

            if (underlying.IsEnum)
            {
                return Enum.Parse(underlying, raw, ignoreCase: true);
            }

            if (underlying == typeof(TimeSpan))
            {
                return TimeSpan.Parse(raw, CultureInfo.InvariantCulture);
            }

            if (underlying == typeof(Guid))
            {
                return Guid.Parse(raw);
            }

            if (underlying == typeof(Uri))
            {
                return new Uri(raw, UriKind.RelativeOrAbsolute);
            }

            return System.Convert.ChangeType(raw, underlying, CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is InvalidCastException or OverflowException or ArgumentException or UriFormatException)
        {
            throw new FormatException(
                $"Configuration key [{key}] has value \"{raw}\", which cannot be read as "
                + $"{underlying.Name}.",
                e);
        }
    }
}
