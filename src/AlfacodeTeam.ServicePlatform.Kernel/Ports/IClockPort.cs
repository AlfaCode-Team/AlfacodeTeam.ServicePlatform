using System;

namespace AlfacodeTeam.ServicePlatform.Ports;

/// <summary>
/// The current time, injected rather than read from a static.
/// </summary>
/// <remarks>
/// <para>
/// WHY A PORT FOR SOMETHING SO SMALL. Everything with an expiry, a schedule, a
/// retry delay or an "is this stale" check reads the clock, and none of it is
/// testable if that read is <c>DateTime.UtcNow</c>. With a port, a test sets the
/// time and asserts the boundary; without one, it sleeps and hopes.
/// </para>
/// <para>
/// UTC, ALWAYS. <see cref="UtcNow"/> is the only absolute-time member, and
/// <see cref="Local"/> is a separate, explicitly-named conversion. A desktop
/// application makes this sharper than a server does: the machine's time zone is
/// the user's, it changes when they travel, and the laptop may be two hours off
/// in the first place. Store and compare UTC; convert only to display.
/// </para>
/// <para>
/// <see cref="Elapsed"/> is a monotonic reading for measuring durations. It must
/// not be derived from the wall clock, which moves backwards when NTP corrects it
/// or when the user fixes their clock — and a negative duration is how a cache
/// entry ends up valid for nineteen hours.
/// </para>
/// </remarks>
public interface IClockPort
{
    /// <summary>The current instant, in UTC.</summary>
    DateTimeOffset UtcNow { get; }

    /// <summary>A monotonic reading for measuring elapsed time. Never goes backwards.</summary>
    TimeSpan Elapsed { get; }

    /// <summary>The machine's time zone, for display conversion only.</summary>
    TimeZoneInfo LocalTimeZone { get; }

    /// <summary>Convert an instant to local time, for display.</summary>
    DateTimeOffset Local(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, LocalTimeZone);
}

/// <summary>The real clock. Bound by default when the application binds nothing else.</summary>
public sealed class SystemClock : IClockPort
{
    private static readonly System.Diagnostics.Stopwatch Monotonic = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>A shared instance. The clock holds no per-caller state.</summary>
    public static SystemClock Instance { get; } = new();

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public TimeSpan Elapsed => Monotonic.Elapsed;

    public TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
}

/// <summary>
/// A clock a test controls.
/// </summary>
/// <remarks>
/// Lives in the kernel rather than a test project on purpose: the PHP kernel ships
/// its identity test helpers for the same reason. A fake everyone needs and nobody
/// ships gets written five times, slightly differently, and the fifth one has a
/// bug in the boundary case the test was written to check.
/// </remarks>
public sealed class FrozenClock : IClockPort
{
    private DateTimeOffset _now;
    private TimeSpan _elapsed;

    public FrozenClock(DateTimeOffset? now = null, TimeZoneInfo? localTimeZone = null)
    {
        _now = now ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        LocalTimeZone = localTimeZone ?? TimeZoneInfo.Utc;
    }

    public DateTimeOffset UtcNow => _now;

    public TimeSpan Elapsed => _elapsed;

    public TimeZoneInfo LocalTimeZone { get; }

    /// <summary>Move the clock forward. Both the wall clock and the monotonic reading advance.</summary>
    public void Advance(TimeSpan by)
    {
        _now = _now.Add(by);
        _elapsed = _elapsed.Add(by);
    }

    /// <summary>Set the wall clock to an exact instant, leaving the monotonic reading alone.</summary>
    /// <remarks>
    /// The asymmetry is the useful part: it reproduces a wall clock that jumped
    /// (an NTP correction, a user fixing their clock, a laptop waking in another
    /// time zone) while elapsed time did not — the case that breaks code which
    /// measures duration by subtracting two wall-clock readings.
    /// </remarks>
    public void SetWallClock(DateTimeOffset instant) => _now = instant;
}
