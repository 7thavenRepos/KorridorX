using KorridorX.Models.BusinessBeneficiaries;
using KorridorX.Models.Enums;
using KorridorX.Models.Recipients;
using KorridorX.Models.Transfers;
using KorridorX.Services.Support;
using Xunit;

namespace KorridorX.Tests;

public sealed class BusinessTransferSupportSnapshotTests
{
    [Fact]
    public void Business_report_records_beneficiary_and_booked_fee_without_destination_details()
    {
        var transfer = new Transfer {
            BusinessProfileId = Guid.NewGuid(), Reference = "KXTR-TEST",
            Status = TransferStatus.RefundPending, SourceCurrencyCode = "NGN",
            DestinationCurrencyCode = "NGN", SourceAmount = 15000m,
            FeeAmount = 101.50m, TotalPayableAmount = 15101.50m,
            BusinessBeneficiary = new BusinessBeneficiary { Name = "Business recipient\r\nextra" },
            BusinessBeneficiaryBankAccount = new BusinessBeneficiaryBankAccount { AccountNumber = "1234567890" },
            Recipient = new Recipient { FirstName = "Unrelated", LastName = "Consumer" }
        };
        var snapshot = TransferSupportSnapshot.Build(transfer, "Please investigate.");
        Assert.Contains("Recipient: Business recipient  extra", snapshot);
        Assert.Contains("Status: RefundPending", snapshot);
        Assert.Contains("Fee: 101.50 NGN", snapshot);
        Assert.Contains("Total charge: 15101.50 NGN", snapshot);
        Assert.DoesNotContain("1234567890", snapshot);
        Assert.DoesNotContain("Unrelated Consumer", snapshot);
    }

    [Fact]
    public void Consumer_snapshot_keeps_consumer_recipient()
    {
        var transfer = new Transfer {
            Recipient = new Recipient { FirstName = "Consumer", LastName = "Recipient" },
            BusinessBeneficiary = new BusinessBeneficiary { Name = "Unrelated business" }
        };
        Assert.Contains("Recipient: Consumer Recipient", TransferSupportSnapshot.Build(transfer, "Help."));
    }

    [Fact]
    public void Missing_business_beneficiary_has_safe_fallback()
    {
        var transfer = new Transfer { BusinessProfileId = Guid.NewGuid() };
        Assert.Contains("Recipient: Recipient", TransferSupportSnapshot.Build(transfer, "Help."));
    }
}
