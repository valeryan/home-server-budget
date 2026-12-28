namespace HomeBudget.Budgeting;

/// <summary>
/// The date and time at home. The container runs in UTC, where it's already tomorrow every evening.
/// </summary>
public class HomeClock(TimeProvider time, IConfiguration config)
{
    private readonly TimeZoneInfo zone =
        TimeZoneInfo.FindSystemTimeZoneById(config.GetRequiredSection("TimeZone").Value!);

    public DateTimeOffset Now => TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone);
    public DateOnly Today => DateOnly.FromDateTime(Now.DateTime);

    public DateTimeOffset AtHome(DateTimeOffset moment) => TimeZoneInfo.ConvertTime(moment, zone);

    /// <summary>How long until the clock at home next shows a time of day.</summary>
    public TimeSpan Until(TimeOnly timeOfDay)
    {
        var now = Now;
        var next = now.Date + timeOfDay.ToTimeSpan();
        if (next <= now.DateTime) next = next.AddDays(1);
        // A time skipped when the clocks go forward happens an hour later instead.
        if (zone.IsInvalidTime(next)) next = next.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(next, zone) - now.UtcDateTime;
    }
}
