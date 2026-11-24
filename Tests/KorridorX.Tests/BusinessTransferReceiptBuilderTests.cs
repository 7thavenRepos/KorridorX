using System.Globalization;
using System.Text.Json;
using KorridorX.Models.BusinessBeneficiaries;
using KorridorX.Models.Customers;
using KorridorX.Models.Enums;
using KorridorX.Models.Transfers;
using KorridorX.Services.BusinessTransfers;
using Xunit;

namespace KorridorX.Tests;

public sealed class BusinessTransferReceiptBuilderTests
{
    [Fact]
    public void Receipt_uses_booked_decimal_strings_business_names_and_masked_bank_account()
    {
        var transfer = Completed();
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var receipt = BusinessTransferReceiptBuilder.Build(transfer);
            Assert.Equal("Ile Eko", receipt.SenderName);
            Assert.Equal("Test beneficiary", receipt.RecipientName);
            Assert.Equal("15000.00", receipt.SourceAmount);
            Assert.Equal("101.50", receipt.FeeAmount);
            Assert.Equal("15101.50", receipt.TotalPayableAmount);
            Assert.Equal("0.000482312345", receipt.CustomerRate);
            Assert.Equal("7.234685175", receipt.DestinationAmount);
            Assert.Equal("NGN", receipt.FeeCurrencyCode);
            Assert.Equal("Test bank", receipt.BankName);
            Assert.Equal("****7890", receipt.MaskedDestination);
            Assert.Equal(transfer.CompletedAt, receipt.CompletedAt);
            var json = JsonSerializer.Serialize(receipt, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Contains("\"sourceAmount\":\"15000.00\"", json);
            Assert.DoesNotContain("1234567890", json);
        }
        finally { CultureInfo.CurrentCulture = originalCulture; }
    }

    [Theory]
    [InlineData(TransferStatus.PendingPayment)]
    [InlineData(TransferStatus.PaymentReceived)]
    [InlineData(TransferStatus.RefundPending)]
    [InlineData(TransferStatus.Cancelled)]
    public void Noncompleted_transfer_has_no_delivery_receipt(TransferStatus status)
    {
        var transfer = Completed();
        transfer.Status = status;
        Assert.Throws<InvalidOperationException>(() => BusinessTransferReceiptBuilder.Build(transfer));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Iban_and_mobile_destinations_are_masked(bool mobile)
    {
        var transfer = Completed();
        if (mobile)
        {
            transfer.BusinessBeneficiaryBankAccount = null;
            transfer.BusinessBeneficiaryMobileWallet = new BusinessBeneficiaryMobileWallet {
                ProviderName = "Test mobile", WalletNumber = "2348012345678"
            };
        }
        else
        {
            transfer.BusinessBeneficiaryBankAccount!.AccountNumber = "";
            transfer.BusinessBeneficiaryBankAccount.Iban = "GB82WEST12345698765432";
        }
        var receipt = BusinessTransferReceiptBuilder.Build(transfer);
        Assert.Equal(mobile ? "****5678" : "****5432", receipt.MaskedDestination);
        Assert.Equal(mobile ? "Test mobile" : "Test bank", receipt.BankName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("123")]
    public void Missing_or_short_destination_is_omitted(string? account)
    {
        var transfer = Completed();
        transfer.BusinessBeneficiaryBankAccount!.AccountNumber = account!;
        Assert.Null(BusinessTransferReceiptBuilder.Build(transfer).MaskedDestination);
    }

    [Fact]
    public void Missing_completion_timestamp_uses_latest_live_completion_event()
    {
        var transfer = Completed();
        var completedAt = transfer.CompletedAt!.Value;
        transfer.CompletedAt = null;
        transfer.TimelineEvents.Add(new TransferTimelineEvent {
            EventType = "TRANSFER_COMPLETED", OccurredAt = completedAt.AddMinutes(-1)
        });
        transfer.TimelineEvents.Add(new TransferTimelineEvent {
            EventType = "TRANSFER_COMPLETED", OccurredAt = completedAt
        });
        transfer.TimelineEvents.Add(new TransferTimelineEvent {
            EventType = "TRANSFER_COMPLETED", OccurredAt = completedAt.AddMinutes(1), IsDeleted = true
        });
        Assert.Equal(completedAt, BusinessTransferReceiptBuilder.Build(transfer).CompletedAt);
    }

    [Fact]
    public void Consumer_record_is_not_a_business_receipt()
    {
        var transfer = Completed();
        transfer.BusinessProfileId = null;
        Assert.Throws<InvalidOperationException>(() => BusinessTransferReceiptBuilder.Build(transfer));
    }

    private static Transfer Completed() => new() {
        BusinessProfileId = Guid.NewGuid(), Status = TransferStatus.Completed, Reference = "KXTR-TEST",
        BusinessProfile = new BusinessProfile { BusinessName = "Ile Eko" },
        BusinessBeneficiary = new BusinessBeneficiary { Name = "Test beneficiary" },
        BusinessBeneficiaryBankAccount = new BusinessBeneficiaryBankAccount {
            BankName = "Test bank", AccountNumber = "1234567890"
        },
        SourceCurrencyCode = "NGN", DestinationCurrencyCode = "GBP",
        SourceAmount = 15000m, FeeAmount = 101.50m, TotalPayableAmount = 15101.50m,
        DestinationAmount = 7.234685175m, CustomerRate = 0.000482312345m,
        CompletedAt = new DateTime(2026, 11, 15, 10, 0, 0, DateTimeKind.Utc)
    };
}
