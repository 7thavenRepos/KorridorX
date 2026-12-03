using KorridorX.Dtos.Wallets;
using KorridorX.Providers.Remittance.Blaaiz.Models;
using KorridorX.Services.PaymentChannels;
using Xunit;

namespace KorridorX.Tests;

public sealed class ConsumerUsdIdentificationPolicyTests
{
    [Theory]
    [InlineData(null, false, true)]
    [InlineData("Failed", true, true)]
    [InlineData("Failed", false, false)]
    [InlineData("Pending", false, false)]
    [InlineData("Pending", true, false)]
    [InlineData("Creating", true, false)]
    [InlineData("Active", true, false)]
    [InlineData("Unknown", true, false)]
    [InlineData("", true, false)]
    public void Only_new_or_explicitly_retryable_failed_accounts_can_collect(string? status, bool retry, bool expected) =>
        Assert.Equal(expected, ConsumerUsdIdentificationPolicy.CanCollect(status, retry));

    [Fact]
    public void Verified_individual_identity_requires_the_exact_saved_id_and_matching_country() =>
        ConsumerUsdIdentificationPolicy.RequireIdentity(Customer("individual-1", "individual", "VERIFIED", "ng"), "individual-1", "NG");

    [Theory]
    [InlineData("another", "individual", "VERIFIED", "NG")]
    [InlineData("individual-1", "business", "VERIFIED", "NG")]
    [InlineData("individual-1", null, "VERIFIED", "NG")]
    [InlineData("individual-1", "individual", "PENDING", "NG")]
    [InlineData("individual-1", "individual", "VERIFIED", null)]
    [InlineData("individual-1", "individual", "VERIFIED", "GB")]
    [InlineData("individual-1", "individual", "VERIFIED", "NGA")]
    [InlineData("individual-1", "individual", "VERIFIED", " NG")]
    public void Unconfirmed_provider_identity_is_rejected(string id, string? type, string status, string? country) =>
        Assert.Throws<InvalidOperationException>(() => ConsumerUsdIdentificationPolicy.RequireIdentity(
            Customer(id, type, status, country), "individual-1", "NG"));

    [Theory]
    [InlineData("NG", "Bank Verification Number", "Bank Verification Number")]
    [InlineData("GB", " National Insurance Number ", "National Insurance Number")]
    [InlineData("US", "Social Security Number", "Social Security Number")]
    public void Label_uses_confirmed_residence_country_and_Nigerian_individual_BVN(string country, string label, string expected)
    {
        var result = ConsumerUsdIdentificationPolicy.Requirement(new() { CustomerType = "individual", Country = country, Label = label }, country);
        Assert.Equal(expected, result.Label);
        Assert.Equal(country, result.CountryCode);
    }

    [Theory]
    [InlineData("business", "NG", "BVN")]
    [InlineData("individual", "US", "BVN")]
    [InlineData("individual", "", "BVN")]
    [InlineData("individual", "NG", "")]
    [InlineData("individual", "NG", "  ")]
    [InlineData("individual", "NG", "BVN\n")]
    [InlineData("individual", "NG", "Tax Identification Number")]
    public void Invalid_identification_descriptor_is_rejected(string type, string country, string label) =>
        Assert.Throws<InvalidOperationException>(() => ConsumerUsdIdentificationPolicy.Requirement(
            new() { CustomerType = type, Country = country, Label = label }, "NG"));

    [Fact]
    public void Unbounded_provider_label_is_rejected() =>
        Assert.Throws<InvalidOperationException>(() => ConsumerUsdIdentificationPolicy.Requirement(
            new() { CustomerType = "individual", Country = "GB", Label = new string('x', 201) }, "GB"));

    [Theory]
    [InlineData("NG", "11122233344", "11122233344")]
    [InlineData("GB", "AB-12/34 CD", "AB-12/34 CD")]
    [InlineData("GB", "  AB12  ", "AB12")]
    [InlineData("GB", "ÄB１２", "ÄB１２")]
    public void Valid_country_specific_values_are_passed_without_identity_fields(string country, string input, string expected) =>
        Assert.Equal(expected, ConsumerUsdIdentificationPolicy.ValidateValue(input, new("Identification", country)));

    [Theory]
    [InlineData("NG", "1112223334")]
    [InlineData("NG", "111222333444")]
    [InlineData("NG", "１１１２２２３３３４４")]
    [InlineData("NG", "11122 33344")]
    [InlineData("GB", null)]
    [InlineData("GB", "ABC")]
    [InlineData("GB", "AB_123")]
    [InlineData("GB", "AB12\n")]
    [InlineData("GB", "\tAB12")]
    public void Invalid_values_are_rejected_without_echoing_the_identifier(string country, string? value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => ConsumerUsdIdentificationPolicy.ValidateValue(value, new("Identification", country)));
        if (!string.IsNullOrEmpty(value)) Assert.DoesNotContain(value, error.Message);
    }

    [Fact]
    public void Generic_value_length_limit_is_enforced_at_64_characters()
    {
        var requirement = new ConsumerWalletIdentificationDto("National identifier", "GB");
        Assert.Equal(new string('A', 64), ConsumerUsdIdentificationPolicy.ValidateValue(new string('A', 64), requirement));
        Assert.Throws<InvalidOperationException>(() => ConsumerUsdIdentificationPolicy.ValidateValue(new string('A', 65), requirement));
    }

    private static BlaaizCustomerData Customer(string id, string? type, string status, string? country) =>
        new() { Id = id, Type = type, VerificationStatus = status, Country = country };
}
