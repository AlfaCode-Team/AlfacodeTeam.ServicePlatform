using System;

namespace AlfacodeTeam.ServicePlatform.Manifest;

/// <summary>
/// Names the embedded resource holding a module's <c>module.json</c>, when
/// convention is not enough.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS EXISTS. In the PHP kernel the manifest is simply the file next to
/// <c>Provider.php</c>, and the reader finds it by reflecting on the class's
/// file name. A compiled assembly has no file next to a class, so the manifest
/// travels INSIDE the assembly as an embedded resource — which keeps the PHP
/// property that matters (a module ships its own declaration, and the kernel
/// reads it rather than being told) while dropping the one that cannot survive
/// compilation (that it is a loose file on disk).
/// </para>
/// <para>
/// Convention handles the normal case, so most modules need no attribute. Declare
/// the manifest in the module's <c>.csproj</c> like this and the reader finds it:
/// </para>
/// <code>
/// &lt;ItemGroup&gt;
///   &lt;EmbeddedResource Include="module.json"&gt;
///     &lt;LogicalName&gt;module.json&lt;/LogicalName&gt;
///   &lt;/EmbeddedResource&gt;
/// &lt;/ItemGroup&gt;
/// </code>
/// <para>
/// The <c>LogicalName</c> is worth setting. Without it MSBuild derives the
/// resource name from the root namespace and folder, so renaming either silently
/// moves the manifest and the module stops booting with a message about a missing
/// file that is plainly right there.
/// </para>
/// <para>
/// Use the attribute when one assembly carries SEVERAL modules and therefore
/// several manifests, which is the one case convention cannot resolve.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ModuleManifestResourceAttribute : Attribute
{
    public ModuleManifestResourceAttribute(string resourceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceName);
        ResourceName = resourceName;
    }

    /// <summary>
    /// The manifest resource's logical name, exactly as
    /// <see cref="System.Reflection.Assembly.GetManifestResourceNames"/> reports it.
    /// </summary>
    public string ResourceName { get; }
}
