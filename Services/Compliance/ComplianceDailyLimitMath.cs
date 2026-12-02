namespace KorridorX.Services.Compliance;

public static class ComplianceDailyLimitMath
{
    private const decimal StorageUpperBound = 1_000_000_000_000_000_000m;

    public static decimal ToReferenceAmount(decimal sourcePrincipal, decimal referenceUnitsPerSourceUnit)
    {
        Validate(sourcePrincipal, nameof(sourcePrincipal), positive: true);
        Validate(referenceUnitsPerSourceUnit, nameof(referenceUnitsPerSourceUnit), positive: true);
        // Round capacity upward so splitting small sends cannot reduce usage to zero.
        var amount = decimal.Round(checked(sourcePrincipal * referenceUnitsPerSourceUnit),
            18, MidpointRounding.ToPositiveInfinity);
        Validate(amount, nameof(sourcePrincipal), positive: true);
        return amount;
    }

    public static decimal Remaining(decimal dailyLimit, decimal consumedAmount, decimal reservedAmount)
    {
        Validate(dailyLimit, nameof(dailyLimit), positive: false);
        Validate(consumedAmount, nameof(consumedAmount), positive: false);
        Validate(reservedAmount, nameof(reservedAmount), positive: false);
        return Math.Max(0m, dailyLimit - consumedAmount - reservedAmount);
    }

    private static void Validate(decimal value, string name, bool positive)
    {
        if (value < 0 || (positive && value == 0) || value >= StorageUpperBound || decimal.Round(value, 18) != value)
            throw new ArgumentOutOfRangeException(name, "The value must fit precision 36, scale 18 and the required positive/non-negative range.");
    }
}
