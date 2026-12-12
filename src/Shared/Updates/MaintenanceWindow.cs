using System.Globalization;

namespace FeeSyncer.Shared;

/// <summary>
/// A daily local-time window such as <c>01:00-05:00</c>. Start greater than end means the window
/// crosses midnight (<c>22:00-04:00</c>). Evaluated on the wall clock, so DST shifts move the window
/// with local time rather than skipping or repeating it.
/// </summary>
public readonly record struct MaintenanceWindow(TimeOnly Start, TimeOnly End)
{
    public static MaintenanceWindow Default { get; } = new(new TimeOnly(1, 0), new TimeOnly(5, 0));

    public static bool TryParse(string? text, out MaintenanceWindow window)
    {
        window = Default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var parts = text.Split('-', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 ||
            !TimeOnly.TryParseExact(parts[0], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !TimeOnly.TryParseExact(parts[1], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ||
            start == end)
        {
            return false;
        }

        window = new MaintenanceWindow(start, end);
        return true;
    }

    public bool IsOpen(DateTimeOffset now, TimeZoneInfo timeZone)
    {
        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, timeZone).DateTime);
        return Start < End
            ? local >= Start && local < End
            : local >= Start || local < End;
    }

    /// <summary>Time until the window next opens (zero when open now).</summary>
    public TimeSpan UntilOpen(DateTimeOffset now, TimeZoneInfo timeZone)
    {
        if (IsOpen(now, timeZone))
            return TimeSpan.Zero;

        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, timeZone).DateTime);
        var wait = Start.ToTimeSpan() - local.ToTimeSpan();
        return wait < TimeSpan.Zero ? wait + TimeSpan.FromDays(1) : wait;
    }

    public override string ToString() => $"{Start:HH\\:mm}-{End:HH\\:mm}";
}
