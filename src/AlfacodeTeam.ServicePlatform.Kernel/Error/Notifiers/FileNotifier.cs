using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Support;

namespace AlfacodeTeam.ServicePlatform.Error.Notifiers;

/// <summary>
/// Appends failures to a local file. The guaranteed fallback.
/// </summary>
/// <remarks>
/// <para>
/// THIS ONE ALWAYS RUNS. Every other notifier is conditional on a routing rule and
/// on something outside the process working; this one needs only a writable
/// folder. It is the reason a failure is never lost because the network was down
/// or the database was the thing that broke.
/// </para>
/// <para>
/// It is also the notifier that matters most in a DESKTOP application. There is no
/// server-side log to go and read: when a user says "it crashed on Tuesday", this
/// file is the entire record, and it is on their machine where a support process
/// can ask for it.
/// </para>
/// <para>
/// SIZE-CAPPED, WITH ONE ROLLOVER. An unbounded log on someone else's laptop is a
/// disk-space bug waiting to be filed, and an error that repeats in a timer loop
/// can write gigabytes overnight. One rollover keeps the previous file, which is
/// what you want when the interesting error is the FIRST one and the loop has been
/// appending ever since.
/// </para>
/// </remarks>
public sealed class FileNotifier : IErrorNotifier
{
    private readonly string _path;
    private readonly long _maxBytes;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="path">
    /// The log file. Defaults to <c>errors.log</c> under
    /// <see cref="KernelPaths.LogDirectory"/> — the user's local app data, because
    /// the install directory is not writable by a standard user.
    /// </param>
    /// <param name="maxBytes">Roll over above this size. Defaults to 8 MB.</param>
    public FileNotifier(string? path = null, long maxBytes = 8L * 1024 * 1024)
    {
        // Path.Combine, NOT KernelPaths.LogFile(), because that one creates the
        // directory. A notifier is constructed while the kernel is being built —
        // before any action has run and possibly before anything has failed — and
        // a constructor that touches the filesystem means every launch creates a
        // logs folder it may never write to, and can THROW during startup on a
        // machine where the profile is redirected or locked down. The directory is
        // created on the first actual write instead.
        _path = path ?? System.IO.Path.Combine(KernelPaths.LogDirectory, "errors.log");
        _maxBytes = maxBytes > 0 ? maxBytes : 8L * 1024 * 1024;
    }

    /// <inheritdoc />
    public string Name => "file";

    /// <summary>The file being written to.</summary>
    public string Path => _path;

    /// <inheritdoc />
    public async Task NotifyAsync(ErrorContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        // CancellationToken.None below, not the caller's: this runs on the failure
        // path, and the failure is often the cancellation. Honouring a token that
        // has already fired would skip writing the record of exactly the events
        // most worth having.
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            RollIfTooLarge();

            var folder = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
            }

            await File.AppendAllTextAsync(_path, Format(context), Encoding.UTF8, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // SWALLOWED, DELIBERATELY. This is the last line of defence: if it
            // cannot write — a full disk, a locked file, a revoked permission —
            // there is nowhere left to report that, and throwing would replace the
            // application's real failure with a logging failure. The original
            // exception is already on its way back to the caller.
        }
        finally
        {
            _gate.Release();
        }
    }

    private void RollIfTooLarge()
    {
        var info = new FileInfo(_path);

        if (!info.Exists || info.Length < _maxBytes)
        {
            return;
        }

        var previous = _path + ".1";

        if (File.Exists(previous))
        {
            File.Delete(previous);
        }

        File.Move(_path, previous);
    }

    private static string Format(ErrorContext context)
    {
        var builder = new StringBuilder(1024);

        builder
            .Append("─── ")
            .Append(context.OccurredAt.ToString("yyyy-MM-dd HH:mm:ss.fff'Z'"))
            .Append("  [")
            .Append(context.Severity)
            .Append("]  ")
            .Append(context.Code)
            .AppendLine();

        builder.Append("  action:      ").AppendLine(context.ActionName);
        builder.Append("  correlation: ").AppendLine(context.CorrelationId);
        builder.Append("  machine:     ").AppendLine(context.MachineName);

        if (context.Layer.Length > 0)
        {
            builder.Append("  layer:       ").AppendLine(context.Layer);
        }

        // Identity by ID, never by email or name. A log file on a user's machine
        // that lists who did what, with their colleagues' addresses in it, is a
        // data-protection problem that nobody chose to create.
        if (context.Identity is not null && !context.Identity.IsGuest)
        {
            builder
                .Append("  identity:    ")
                .Append(context.Identity.UserId)
                .Append(" @ ")
                .AppendLine(context.Identity.TenantId.Length == 0 ? "-" : context.Identity.TenantId);
        }

        if (context.Diagnostics.Count > 0)
        {
            builder.AppendLine("  diagnostics:");
            foreach (var pair in context.Diagnostics)
            {
                builder.Append("    ").Append(pair.Key).Append(" = ").AppendLine(pair.Value?.ToString() ?? "null");
            }
        }

        builder.AppendLine("  exception:");
        foreach (var line in context.DescribeChain().Split('\n'))
        {
            if (line.Length > 0)
            {
                builder.Append("    ").AppendLine(line.TrimEnd('\r'));
            }
        }

        if (context.Exception.StackTrace is { Length: > 0 } stack)
        {
            builder.AppendLine("  stack:");
            builder.AppendLine(stack);
        }

        builder.AppendLine();
        return builder.ToString();
    }
}
