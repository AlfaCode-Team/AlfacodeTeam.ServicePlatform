using System;
using System.IO;
using System.Reflection;

namespace AlfacodeTeam.ServicePlatform.Support;

/// <summary>
/// Where a desktop application's files belong.
/// </summary>
/// <remarks>
/// <para>
/// WHY THE KERNEL ANSWERS THIS AT ALL. The PHP kernel has <c>Paths</c> helpers
/// resolving against a project root, because a web application's files live under
/// the application. A desktop application's do NOT, and getting it wrong is not a
/// style question: the install directory under <c>Program Files</c> is NOT
/// WRITABLE by a standard user. An application that puts its database, its log or
/// its cache next to its executable works perfectly for the developer who built it
/// and fails on the first machine where someone is not an administrator.
/// </para>
/// <para>
/// So the rule the whole type encodes: READ from the install directory, WRITE to
/// the user's data directory. <see cref="InstallDirectory"/> for the first,
/// everything else for the second.
/// </para>
/// <para>
/// <see cref="RoamingDataDirectory"/> is separate from
/// <see cref="DataDirectory"/> on purpose. On a managed Windows network the
/// roaming profile is copied between machines at sign-in, so a 3GB local cache
/// put there turns into a three-minute login for every user. Preferences roam;
/// databases, caches and logs do not.
/// </para>
/// </remarks>
public static class KernelPaths
{
    private static string? _applicationName;

    /// <summary>
    /// The folder name used under the user's profile. Defaults to the entry
    /// assembly's name.
    /// </summary>
    /// <remarks>
    /// Set it once at startup if the executable name is not what you want on disk.
    /// Changing it after files have been written strands them.
    /// </remarks>
    public static string ApplicationName
    {
        get => _applicationName ??= DeriveApplicationName();
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            _applicationName = value;
        }
    }

    /// <summary>
    /// Where the application is installed. READ-ONLY in practice — assume a
    /// standard user cannot write here.
    /// </summary>
    public static string InstallDirectory => AppContext.BaseDirectory;

    /// <summary>
    /// Per-user, per-machine data: the local database, generated documents,
    /// anything that should not roam.
    /// </summary>
    public static string DataDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ApplicationName);

    /// <summary>
    /// Per-user data that SHOULD follow the user between machines: preferences,
    /// window layouts. Keep it small.
    /// </summary>
    public static string RoamingDataDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ApplicationName);

    /// <summary>Logs. Under <see cref="DataDirectory"/>, because logs do not roam.</summary>
    public static string LogDirectory => Path.Combine(DataDirectory, "logs");

    /// <summary>
    /// Disposable cache. Under <see cref="DataDirectory"/>, and safe to delete at
    /// any time — nothing here may be the only copy of anything.
    /// </summary>
    public static string CacheDirectory => Path.Combine(DataDirectory, "cache");

    /// <summary>Application-owned file storage: attachments, exports.</summary>
    public static string StorageDirectory => Path.Combine(DataDirectory, "storage");

    /// <summary>A path inside <see cref="DataDirectory"/>, with its folder created.</summary>
    public static string DataFile(params string[] segments) => EnsureFileFolder(DataDirectory, segments);

    /// <summary>A path inside <see cref="LogDirectory"/>, with its folder created.</summary>
    public static string LogFile(string fileName = "errors.log") => EnsureFileFolder(LogDirectory, new[] { fileName });

    /// <summary>A path inside <see cref="CacheDirectory"/>, with its folder created.</summary>
    public static string CacheFile(params string[] segments) => EnsureFileFolder(CacheDirectory, segments);

    /// <summary>A path inside <see cref="InstallDirectory"/>. No folder is created — it is read-only.</summary>
    public static string InstallFile(params string[] segments)
    {
        var parts = new string[segments.Length + 1];
        parts[0] = InstallDirectory;
        Array.Copy(segments, 0, parts, 1, segments.Length);
        return Path.Combine(parts);
    }

    /// <summary>
    /// Create a directory if it is missing, returning it.
    /// </summary>
    /// <remarks>
    /// Never throws for an existing directory, and deliberately does not catch a
    /// genuine permission failure: an application that cannot create its own data
    /// directory has nowhere to put anything, and discovering that at startup is
    /// far better than discovering it when the first save fails.
    /// </remarks>
    public static string EnsureDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string EnsureFileFolder(string root, string[] segments)
    {
        var parts = new string[segments.Length + 1];
        parts[0] = root;
        Array.Copy(segments, 0, parts, 1, segments.Length);

        var full = Path.Combine(parts);
        var folder = Path.GetDirectoryName(full);

        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
        }

        return full;
    }

    private static string DeriveApplicationName()
    {
        var entry = Assembly.GetEntryAssembly()?.GetName().Name;

        if (!string.IsNullOrWhiteSpace(entry))
        {
            return entry;
        }

        // No entry assembly means a test host or a native host. A fixed name is
        // better than an empty one, which would put files directly in AppData.
        return "ServicePlatformApp";
    }
}
