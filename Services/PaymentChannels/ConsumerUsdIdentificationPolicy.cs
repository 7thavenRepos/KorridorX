using KorridorX.Dtos.Wallets;
using KorridorX.Providers.Remittance.Blaaiz.Models;

namespace KorridorX.Services.PaymentChannels;

public static class ConsumerUsdIdentificationPolicy
{
    public static bool CanCollect(string? accountStatus, bool canRetry) =>
        accountStatus is null || accountStatus == "Failed" && canRetry;

    public static void RequireIdentity(BlaaizCustomerData customer, string expectedId, string country)
    {
        BusinessPrincipalReceivingAccountPolicy.RequireVerifiedProviderCustomer(expectedId,
            customer.Id, customer.Type, customer.VerificationStatus, "individual");
        if (!ValidCountry(customer.Country) || !ValidCountry(country) ||
            !string.Equals(customer.Country, country, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The verified receiving-account holder's country could not be confirmed. Review verification before continuing.");
    }

    public static ConsumerWalletIdentificationDto Requirement(BlaaizIdentificationTypeData requirement, string country)
    {
        if (!string.Equals(requirement.CustomerType, "individual", StringComparison.OrdinalIgnoreCase) ||
            !ValidCountry(requirement.Country) || !string.Equals(requirement.Country, country, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(requirement.Label) || requirement.Label.Length > 200 || requirement.Label.Any(char.IsControl))
            throw new InvalidOperationException("The provider's individual identification requirement could not be confirmed. Check verification before submitting identification.");
        var label = requirement.Label.Trim();
        if (country.Equals("NG", StringComparison.OrdinalIgnoreCase) &&
            !label.Equals("Bank Verification Number", StringComparison.OrdinalIgnoreCase) &&
            !label.Equals("BVN", StringComparison.OrdinalIgnoreCase) &&
            !label.Equals("Bank Verification Number (BVN)", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The provider's Nigerian individual identification requirement did not match BVN. Contact support before submitting identification.");
        return new(label, country.ToUpperInvariant());
    }

    public static string ValidateValue(string? input, ConsumerWalletIdentificationDto requirement)
    {
        var value = input?.Trim() ?? "";
        if (input?.Any(char.IsControl) == true || value.Length < 4 || value.Length > 64 ||
            value.Any(c => !(char.IsLetterOrDigit(c) || c is ' ' or '-' or '/')))
            throw new InvalidOperationException("Enter identification using 4 to 64 letters, digits, spaces, hyphens or slashes.");
        if (requirement.CountryCode == "NG" && (value.Length != 11 || value.Any(c => c < '0' || c > '9')))
            throw new InvalidOperationException("Enter your 11-digit Bank Verification Number (BVN).");
        return value;
    }

    private static bool ValidCountry(string? country) => country is { Length: 2 } &&
        country.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z');
}
