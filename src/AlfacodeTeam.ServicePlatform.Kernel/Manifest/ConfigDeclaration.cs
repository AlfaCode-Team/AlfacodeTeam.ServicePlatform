using System;

namespace AlfacodeTeam.ServicePlatform.Manifest;

/// <summary>The type a declared setting must parse as.</summary>
public enum ConfigValueType
{
    String = 0,
    Integer = 1,
    Float = 2,
    Boolean = 3,
    Path = 4,
}

/// <summary>
/// One setting a module reads, declared in its <c>module.json</c> <c>config[]</c>.
/// </summary>
/// <remarks>
/// <para>
/// EVERY SETTING A MODULE READS MUST BE DECLARED, or the boot fails. That rule is
/// the reason a missing setting is a startup error naming the module that wanted
/// it, rather than a <c>null</c> surfacing three screens deep as an empty list.
/// </para>
/// <para>
/// The three shapes and their difference are load-bearing, exactly as in the PHP
/// kernel:
/// </para>
/// <list type="table">
/// <listheader><term>Declaration</term><description>Effect</description></listheader>
/// <item>
///   <term>has <see cref="Default"/></term>
///   <description>works out of the box with the documented value</description>
/// </item>
/// <item>
///   <term><see cref="Required"/>, no default</term>
///   <description>
///   boot FAILS until a real value is supplied. An empty string counts as
///   missing, because a secret that defaulted to <c>""</c> is a secret nobody
///   notices is absent.
///   </description>
/// </item>
/// <item>
///   <term>optional, no default</term>
///   <description>
///   absent is fine, and the module's own internal fallback applies. Note the
///   asymmetry this protects: an empty string is a VALUE, and it would beat the
///   module's fallback.
///   </description>
/// </item>
/// </list>
/// </remarks>
public sealed record ConfigDeclaration
{
    /// <summary>The setting key, e.g. <c>INVOICE_CURRENCY</c>.</summary>
    public required string Key { get; init; }

    /// <summary>The type the value must parse as. Defaults to <see cref="ConfigValueType.String"/>.</summary>
    public ConfigValueType Type { get; init; } = ConfigValueType.String;

    /// <summary>Must a value be present? Defaults to <c>true</c>, matching the PHP kernel.</summary>
    public bool Required { get; init; } = true;

    /// <summary>The documented default, or <c>null</c> when there is none.</summary>
    public string? Default { get; init; }

    /// <summary>A one-line description, used by tooling that writes a settings template.</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>Does <paramref name="value"/> satisfy <see cref="Type"/>?</summary>
    public bool IsValid(string value) => Type switch
    {
        ConfigValueType.Integer => long.TryParse(value, out _),
        ConfigValueType.Float => double.TryParse(
            value,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out _),
        ConfigValueType.Boolean => value.ToLowerInvariant()
            is "true" or "false" or "1" or "0" or "yes" or "no" or "on" or "off",
        // A path is NOT checked for existence. A setting that names a folder the
        // installer creates on first run would fail a boot that demanded the
        // folder already be there, and "the value looks like a path" is all this
        // can honestly verify.
        ConfigValueType.Path => value.Length > 0
            && value.IndexOfAny(System.IO.Path.GetInvalidPathChars()) < 0,
        _ => true,
    };
}
