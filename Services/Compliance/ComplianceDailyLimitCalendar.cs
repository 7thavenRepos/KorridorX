using NodaTime;

namespace KorridorX.Services.Compliance;

public sealed record ComplianceDailyLimitWindow(
    DateOnly UsageDate, string TimeZoneId, DateTime WindowStartUtc, DateTime WindowEndUtc);

public static class ComplianceDailyLimitCalendar
{
    // Use the package's embedded IANA dataset on every host. OS timezone history
    // differs between Windows and Linux, including entire skipped dates.
    public static string TimeZoneDataVersion => DateTimeZoneProviders.Tzdb.VersionId;

    public static ComplianceDailyLimitWindow GetWindow(DateTime acceptedAtUtc, string timeZoneId)
    {
        if (acceptedAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Acceptance time must be UTC.", nameof(acceptedAtUtc));
        ArgumentException.ThrowIfNullOrWhiteSpace(timeZoneId);
        var zone = DateTimeZoneProviders.Tzdb.GetZoneOrNull(timeZoneId)
            ?? throw new TimeZoneNotFoundException($"Unknown IANA timezone: {timeZoneId}.");

        var instant = global::NodaTime.Instant.FromDateTimeUtc(acceptedAtUtc);
        var date = instant.InZone(zone).Date;
        var start = zone.AtStartOfDay(date).ToInstant().ToDateTimeUtc();
        var nextDate = date.PlusDays(1);
        DateTime end;
        while (true)
        {
            try
            {
                end = zone.AtStartOfDay(nextDate).ToInstant().ToDateTimeUtc();
                break;
            }
            catch (SkippedTimeException)
            {
                // A date-line change can skip an entire calendar date. The
                // exclusive end is the start of the next date that exists.
                nextDate = nextDate.PlusDays(1);
            }
        }
        if (end <= start || acceptedAtUtc < start || acceptedAtUtc >= end)
            throw new InvalidOperationException("The jurisdiction day does not contain the acceptance time.");
        return new(new DateOnly(date.Year, date.Month, date.Day), zone.Id, start, end);
    }
}
