using Microsoft.Extensions.Options;

namespace KorridorX.Configuration;

public sealed class BusinessOwnerSignaOptions
{
    public const string SectionName = "BusinessOwnerSigna";
    public bool IsEnabled { get; set; } = false;
}

public sealed class BusinessOwnerSignaOptionsValidator(
    IOptions<SignaOptions> signaOptions,
    IOptions<BlaaizOptions> providerOptions) : IValidateOptions<BusinessOwnerSignaOptions>
{
    public ValidateOptionsResult Validate(string? name, BusinessOwnerSignaOptions options)
    {
        if (!options.IsEnabled) return ValidateOptionsResult.Success;
        if (!signaOptions.Value.IsEnabled || !providerOptions.Value.IsEnabled ||
            !Guid.TryParseExact(signaOptions.Value.ProviderBusinessId, "D", out var businessId) || businessId == Guid.Empty)
            return ValidateOptionsResult.Fail("Business-owner verification requires enabled Signa and the confirmed provider merchant connection.");
        return ValidateOptionsResult.Success;
    }
}
