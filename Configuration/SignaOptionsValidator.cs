using Microsoft.Extensions.Options;

namespace KorridorX.Configuration;

public sealed class SignaOptionsValidator : IValidateOptions<SignaOptions>
{
    public ValidateOptionsResult Validate(string? name, SignaOptions options)
    {
        if (!options.IsEnabled) return ValidateOptionsResult.Success;
        var errors = new List<string>();
        if (!Guid.TryParse(options.ProviderBusinessId, out var businessId) || businessId == Guid.Empty)
            errors.Add("Signa requires the confirmed provider business ID for this connection.");
        if (options.RedirectUrl is not null && (!Uri.TryCreate(options.RedirectUrl, UriKind.Absolute, out var redirect) ||
            redirect.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(redirect.UserInfo) ||
            !string.IsNullOrEmpty(redirect.Fragment) || options.RedirectUrl.Length > 2048))
            errors.Add("Signa redirect must be a configured HTTPS URL without credentials or fragments.");
        if (options.ReconciliationIntervalSeconds is < 5 or > 3600 ||
            options.ReconciliationBatchSize is < 1 or > 100 ||
            options.ReconciliationMinimumAgeSeconds is < 5 or > 3600)
            errors.Add("Signa reconciliation settings are outside their supported bounds.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
