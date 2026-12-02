using System.Globalization;
using System.Text.RegularExpressions;
using KorridorX.Models.Enums;
using Microsoft.EntityFrameworkCore;
using NodaTime;

namespace KorridorX.Services.Compliance;

public static class AdminDailyLimitRules
{
    public static string Text(string? value, int maximum, string field)
    {
        value = value?.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum || value.Any(char.IsControl))
            throw new InvalidOperationException($"{field} is required and must be at most {maximum} characters without control characters.");
        return value;
    }

    public static decimal Amount(string? input)
    {
        var value = Text(input, 37, "Daily limit");
        if (!Regex.IsMatch(value, @"^(?:0|[1-9][0-9]{0,17})(?:\.[0-9]{1,18})?$", RegexOptions.CultureInvariant) ||
            !decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount))
            throw new InvalidOperationException("Enter a non-negative daily amount using digits and an optional decimal point.");
        var canonical = value.Contains('.') ? value.TrimEnd('0').TrimEnd('.') : value;
        if (Money(amount) != canonical)
            throw new InvalidOperationException("The daily amount has more precision than can be stored exactly.");
        _ = ComplianceDailyLimitMath.Remaining(amount, 0, 0);
        return amount;
    }

    public static string Money(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    public static DateTime Midnight(DateOnly date, string zoneId)
    {
        var zone = DateTimeZoneProviders.Tzdb.GetZoneOrNull(zoneId)
            ?? throw new InvalidOperationException("Choose a timezone from the server's jurisdiction timezone list.");
        try { return zone.AtStartOfDay(new LocalDate(date.Year, date.Month, date.Day)).ToInstant().ToDateTimeUtc(); }
        catch (SkippedTimeException) { throw new InvalidOperationException("That calendar date does not exist in this jurisdiction."); }
    }

    public static void Revision(long expected, long actual)
    {
        if (expected < 1 || expected != actual)
            throw new DbUpdateConcurrencyException("This record changed. Refresh and review the latest version.");
    }

    public static void Subject(ComplianceDailyLimitSubjectType type, Guid id)
    {
        if (!Enum.IsDefined(type) || id == Guid.Empty)
            throw new InvalidOperationException("Choose a valid persisted financial subject.");
    }

    public static void CustomerType(CustomerType type)
    {
        if (type is not (Models.Enums.CustomerType.Individual or Models.Enums.CustomerType.Business))
            throw new InvalidOperationException("Choose individual or business policy classification.");
    }
}
