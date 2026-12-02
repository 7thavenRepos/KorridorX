using KorridorX.Services.Compliance;

namespace KorridorX.Tests;

public sealed class ComplianceDailyLimitPolicyFoundationTests
{
    [Fact]
    public void Lagos_day_is_midnight_to_exclusive_next_midnight()
    {
        var day = ComplianceDailyLimitCalendar.GetWindow(Utc(2026, 11, 24, 12), "Africa/Lagos");
        Assert.Equal(new DateOnly(2026, 11, 24), day.UsageDate);
        Assert.Equal(Utc(2026, 11, 23, 23), day.WindowStartUtc);
        Assert.Equal(Utc(2026, 11, 24, 23), day.WindowEndUtc);
        Assert.Equal(new DateOnly(2026, 11, 25),
            ComplianceDailyLimitCalendar.GetWindow(day.WindowEndUtc, "Africa/Lagos").UsageDate);
    }

    [Theory]
    [InlineData(2026, 3, 8, 23)]
    [InlineData(2026, 11, 1, 25)]
    public void Daylight_saving_changes_calendar_day_length(int year, int month, int day, int hours)
    {
        var window = ComplianceDailyLimitCalendar.GetWindow(Utc(year, month, day, 14), "America/New_York");
        Assert.Equal((double)hours, (window.WindowEndUtc - window.WindowStartUtc).TotalHours);
    }

    [Fact]
    public void Repeated_hour_has_one_day()
    {
        Assert.Equal(
            ComplianceDailyLimitCalendar.GetWindow(Utc(2026, 11, 1, 5).AddMinutes(30), "America/New_York"),
            ComplianceDailyLimitCalendar.GetWindow(Utc(2026, 11, 1, 6).AddMinutes(30), "America/New_York"));
    }

    [Fact]
    public void Midnight_gap_and_skipped_date_use_first_valid_boundary()
    {
        Assert.Equal(Utc(2018, 11, 4, 3),
            ComplianceDailyLimitCalendar.GetWindow(Utc(2018, 11, 4, 12), "America/Sao_Paulo").WindowStartUtc);
        var apia = ComplianceDailyLimitCalendar.GetWindow(Utc(2011, 12, 29, 22), "Pacific/Apia");
        Assert.Equal(Utc(2011, 12, 30, 10), apia.WindowEndUtc);
        Assert.Equal(new DateOnly(2011, 12, 31),
            ComplianceDailyLimitCalendar.GetWindow(apia.WindowEndUtc, "Pacific/Apia").UsageDate);
    }

    [Theory]
    [InlineData(-10000, 3)]
    [InlineData(-1, 3)]
    [InlineData(0, 4)]
    [InlineData(1, 4)]
    public void Historical_midnight_boundary_preserves_subsecond_acceptance(long ticks, int expectedDay)
    {
        var boundary = Utc(2018, 11, 4, 3);
        var acceptance = boundary.AddTicks(ticks);
        var window = ComplianceDailyLimitCalendar.GetWindow(acceptance, "America/Sao_Paulo");
        Assert.Equal(new DateOnly(2018, 11, expectedDay), window.UsageDate);
        Assert.True(acceptance >= window.WindowStartUtc && acceptance < window.WindowEndUtc);
        Assert.Equal(boundary, expectedDay == 3 ? window.WindowEndUtc : window.WindowStartUtc);
    }

    [Theory]
    [InlineData(-10000, 29)]
    [InlineData(-1, 29)]
    [InlineData(0, 31)]
    [InlineData(1, 31)]
    public void Skipped_date_boundary_preserves_subsecond_acceptance(long ticks, int expectedDay)
    {
        var boundary = Utc(2011, 12, 30, 10);
        var acceptance = boundary.AddTicks(ticks);
        var window = ComplianceDailyLimitCalendar.GetWindow(acceptance, "Pacific/Apia");
        Assert.Equal(new DateOnly(2011, 12, expectedDay), window.UsageDate);
        Assert.True(acceptance >= window.WindowStartUtc && acceptance < window.WindowEndUtc);
        Assert.Equal(boundary, expectedDay == 29 ? window.WindowEndUtc : window.WindowStartUtc);
    }

    [Theory]
    [InlineData(-10000, 1994, 12, 30)]
    [InlineData(-1, 1994, 12, 30)]
    [InlineData(0, 1995, 1, 1)]
    [InlineData(1, 1995, 1, 1)]
    public void Skipped_date_at_year_boundary_has_one_exclusive_reset(long ticks, int year, int month, int day)
    {
        var boundary = Utc(1994, 12, 31, 10);
        var acceptance = boundary.AddTicks(ticks);
        var window = ComplianceDailyLimitCalendar.GetWindow(acceptance, "Pacific/Kiritimati");
        Assert.Equal(new DateOnly(year, month, day), window.UsageDate);
        Assert.True(acceptance >= window.WindowStartUtc && acceptance < window.WindowEndUtc);
        Assert.Equal(boundary, year == 1994 ? window.WindowEndUtc : window.WindowStartUtc);
    }

    [Fact]
    public void Jurisdiction_calendar_uses_versioned_Iana_data_without_a_system_zone_lookup()
    {
        Assert.StartsWith("TZDB: 2026f", ComplianceDailyLimitCalendar.TimeZoneDataVersion);
        // IANA IDs are the persisted jurisdiction contract; Windows aliases do
        // not silently pick a territory or bring OS-dependent rules back in.
        Assert.Throws<TimeZoneNotFoundException>(() =>
            ComplianceDailyLimitCalendar.GetWindow(Utc(2026, 11, 24), "Eastern Standard Time"));
    }

    [Fact]
    public void All_Iana_zones_have_contiguous_usable_days_for_the_current_launch_year()
    {
        foreach (var zoneId in NodaTime.DateTimeZoneProviders.Tzdb.Ids)
        {
            var acceptance = Utc(2026, 1, 1, 12);
            for (var day = 0; day < 365; day++, acceptance = acceptance.AddDays(1))
            {
                var window = ComplianceDailyLimitCalendar.GetWindow(acceptance, zoneId);
                Assert.True(window.WindowStartUtc <= acceptance && acceptance < window.WindowEndUtc,
                    $"{zoneId}: {acceptance:O}");
                Assert.Equal(window.WindowEndUtc,
                    ComplianceDailyLimitCalendar.GetWindow(window.WindowEndUtc, zoneId).WindowStartUtc);
                Assert.Equal(window.UsageDate,
                    ComplianceDailyLimitCalendar.GetWindow(window.WindowEndUtc.AddTicks(-1), zoneId).UsageDate);
            }
        }
    }

    [Fact]
    public void Repeated_midnight_uses_one_25_hour_day()
    {
        var first = ComplianceDailyLimitCalendar.GetWindow(Utc(2024, 11, 3, 4).AddMinutes(30), "America/Havana");
        var repeated = ComplianceDailyLimitCalendar.GetWindow(Utc(2024, 11, 3, 5).AddMinutes(30), "America/Havana");
        Assert.Equal(first, repeated);
        Assert.Equal(new DateOnly(2024, 11, 3), first.UsageDate);
        Assert.Equal(Utc(2024, 11, 3, 4), first.WindowStartUtc);
        Assert.Equal(Utc(2024, 11, 4, 5), first.WindowEndUtc);
    }

    [Fact]
    public void Pinned_rules_include_the_cancelled_Havana_fallback_in_2026()
    {
        var window = ComplianceDailyLimitCalendar.GetWindow(Utc(2026, 11, 1, 12), "America/Havana");
        Assert.Equal(Utc(2026, 11, 1, 4), window.WindowStartUtc);
        Assert.Equal(Utc(2026, 11, 2, 4), window.WindowEndUtc);
    }

    [Fact]
    public void Historical_noncontiguous_date_cannot_create_an_overlapping_allowance()
    {
        // This rollback returns to the previous calendar date after its first
        // next-midnight boundary. A single day window cannot represent it.
        Assert.Throws<InvalidOperationException>(() => ComplianceDailyLimitCalendar.GetWindow(
            Utc(1987, 10, 25, 3).AddMinutes(30), "America/Goose_Bay"));
    }

    [Fact]
    public void Calendar_rejects_unspecified_time_and_unknown_zone()
    {
        Assert.Throws<ArgumentException>(() => ComplianceDailyLimitCalendar.GetWindow(new DateTime(2026, 11, 24), "UTC"));
        Assert.Throws<TimeZoneNotFoundException>(() => ComplianceDailyLimitCalendar.GetWindow(Utc(2026, 11, 24), "Unknown/KorridorX"));
    }

    [Fact]
    public void Conversion_preserves_fractional_capacity_and_pending_usage()
    {
        Assert.Equal(250m, ComplianceDailyLimitMath.ToReferenceAmount(200m, 1.25m));
        Assert.Equal(300m, ComplianceDailyLimitMath.ToReferenceAmount(300m, 1m));
        Assert.Equal(0.000000000000000001m,
            ComplianceDailyLimitMath.ToReferenceAmount(0.0000000001m, 0.0000000001m));
        Assert.Equal(200m, ComplianceDailyLimitMath.Remaining(1000m, 300m, 500m));
        Assert.Equal(0m, ComplianceDailyLimitMath.Remaining(100m, 300m, 500m));
    }

    [Fact]
    public void Invalid_values_cannot_create_capacity()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ComplianceDailyLimitMath.ToReferenceAmount(0m, 1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => ComplianceDailyLimitMath.ToReferenceAmount(1m, -1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => ComplianceDailyLimitMath.ToReferenceAmount(1m, 0.0000000000000000001m));
        Assert.Throws<ArgumentOutOfRangeException>(() => ComplianceDailyLimitMath.ToReferenceAmount(999_999_999_999_999_999m, 2m));
        Assert.Throws<ArgumentOutOfRangeException>(() => ComplianceDailyLimitMath.Remaining(100m, -1m, 0m));
    }

    private static DateTime Utc(int year, int month, int day, int hour = 0) => new(year, month, day, hour, 0, 0, DateTimeKind.Utc);
}
