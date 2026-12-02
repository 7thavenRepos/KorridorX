using Microsoft.Extensions.Options;

namespace KorridorX.Configuration;

public sealed class ComplianceDailyLimitOptions
{
    public const string SectionName = "ComplianceDailyLimits";
    public bool IsEnabled { get; set; } = false;
    public int MaxFxAgeSeconds { get; set; } = 60;
}

public sealed class ComplianceDailyLimitOptionsValidator : IValidateOptions<ComplianceDailyLimitOptions>
{
    public ValidateOptionsResult Validate(string? name, ComplianceDailyLimitOptions options) =>
        options.MaxFxAgeSeconds is >= 5 and <= 300
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Daily-limit FX age must be between 5 and 300 seconds.");
}
