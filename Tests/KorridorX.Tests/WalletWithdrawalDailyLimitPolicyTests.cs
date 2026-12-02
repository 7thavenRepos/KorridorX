using KorridorX.Dtos.WalletWithdrawals;
using KorridorX.Models.Enums;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Payments;
using KorridorX.Models.WalletWithdrawals;
using KorridorX.Services.PaymentChannels;
using KorridorX.Services.WalletWithdrawals;
using Xunit;

namespace KorridorX.Tests;

public sealed class WalletWithdrawalDailyLimitPolicyTests
{
    [Fact]
    public void Individual_capacity_uses_profile_id_instead_of_login_wallet_owner()
    {
        var login = Guid.NewGuid();
        var profile = Guid.NewGuid();
        var context = Context(false, login, profile);
        Assert.Equal((ComplianceDailyLimitSubjectType.CustomerProfile, profile),
            WalletWithdrawalDailyLimitPolicy.Subject(context));
        var row = Withdrawal();
        row.OwnerId = login;
        row.CustomerProfileId = profile;
        Assert.Equal((ComplianceDailyLimitSubjectType.CustomerProfile, profile),
            WalletWithdrawalDailyLimitPolicy.Subject(row));
        Assert.NotEqual(login, WalletWithdrawalDailyLimitPolicy.Subject(row).SubjectId);
    }

    [Fact]
    public void Business_actors_share_company_capacity_independently_of_requested_by_user()
    {
        var company = Guid.NewGuid();
        var row = Withdrawal();
        row.OwnerType = FinancialAccountOwnerType.Business;
        row.OwnerId = company;
        row.BusinessProfileId = company;
        row.CustomerProfileId = null;
        row.RequestedByUserId = Guid.NewGuid();
        var first = WalletWithdrawalDailyLimitPolicy.Subject(row);
        row.RequestedByUserId = Guid.NewGuid();
        Assert.Equal(first, WalletWithdrawalDailyLimitPolicy.Subject(row));
        Assert.Equal((ComplianceDailyLimitSubjectType.BusinessProfile, company), first);
        Assert.Equal(first, WalletWithdrawalDailyLimitPolicy.Subject(Context(true, company, null)));
    }

    [Theory]
    [InlineData("missing-profile")]
    [InlineData("conflicting-business")]
    [InlineData("wrong-company")]
    [InlineData("unknown-owner-type")]
    [InlineData("missing-wallet")]
    public void Ambiguous_persisted_financial_subject_is_rejected(string change)
    {
        var row = Withdrawal();
        switch (change)
        {
            case "missing-profile": row.CustomerProfileId = null; break;
            case "conflicting-business": row.BusinessProfileId = Guid.NewGuid(); break;
            case "wrong-company":
                row.OwnerType = FinancialAccountOwnerType.Business;
                row.BusinessProfileId = Guid.NewGuid(); row.CustomerProfileId = null; break;
            case "unknown-owner-type": row.OwnerType = (FinancialAccountOwnerType)999; break;
            case "missing-wallet": row.FinancialAccountId = Guid.Empty; break;
        }
        Assert.Throws<InvalidOperationException>(() => WalletWithdrawalDailyLimitPolicy.Subject(row));
    }

    [Theory]
    [InlineData("wrong-wallet-owner")]
    [InlineData("business-profile-conflict")]
    [InlineData("non-customer-wallet")]
    [InlineData("wrong-wallet-type")]
    public void Context_subject_must_match_the_persisted_wallet(string change)
    {
        var context = Context(false, Guid.NewGuid(), Guid.NewGuid());
        if (change == "wrong-wallet-owner") context.Wallet.OwnerId = Guid.NewGuid();
        if (change == "business-profile-conflict") context = context with { Business = true };
        if (change == "non-customer-wallet") context.Wallet.AccountType = (FinancialAccountType)999;
        if (change == "wrong-wallet-type") context.Wallet.OwnerType = FinancialAccountOwnerType.Business;
        Assert.Throws<InvalidOperationException>(() => WalletWithdrawalDailyLimitPolicy.Subject(context));
    }

    [Fact]
    public void Inclusive_wallet_debit_excludes_provider_fee_from_daily_principal()
    {
        var row = Withdrawal();
        Assert.Equal(97m, WalletWithdrawalDailyLimitPolicy.Principal(row));
        Assert.Equal(97m, WalletWithdrawalDailyLimitPolicy.Principal(Quote()));
        Assert.NotEqual(row.TotalWalletDebit, WalletWithdrawalDailyLimitPolicy.Principal(row));
    }

    [Theory]
    [InlineData("wallet-debit")]
    [InlineData("recipient")]
    [InlineData("provider-fee")]
    [InlineData("new-korridorx-fee")]
    [InlineData("unknown-fee-policy")]
    [InlineData("zero-principal")]
    public void Unreconciled_or_new_fee_contract_cannot_silently_change_principal(string change)
    {
        var row = Withdrawal();
        switch (change)
        {
            case "wallet-debit": row.TotalWalletDebit = 101m; break;
            case "recipient": row.ExpectedRecipientAmount = 98m; break;
            case "provider-fee": row.ProviderFee = -1m; break;
            case "new-korridorx-fee": row.KorridorXFee = 1m; break;
            case "unknown-fee-policy": row.KorridorXFeePolicy = "UNREVIEWED"; break;
            case "zero-principal": row.ExpectedRecipientAmount = 0m; row.ProviderFee = 100m; break;
        }
        Assert.Throws<InvalidOperationException>(() => WalletWithdrawalDailyLimitPolicy.Principal(row));
    }

    [Fact]
    public void Known_rejected_provider_retry_keeps_the_original_economic_capacity_receipt()
    {
        var receipt = Guid.NewGuid();
        var payout = PayoutWithRetry(receipt, receipt);
        Assert.Equal(receipt, WalletWithdrawalDailyLimitPolicy.BoundReceipt(payout, required: true));
        Assert.Equal(receipt, WalletWithdrawalDailyLimitPolicy.BoundReceipt(payout, required: false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Mixed_or_replaced_attempt_capacity_is_never_accepted_as_the_original_hold(bool missingOriginal)
    {
        var payout = PayoutWithRetry(missingOriginal ? null : Guid.NewGuid(), Guid.NewGuid());
        Assert.Throws<InvalidOperationException>(() => WalletWithdrawalDailyLimitPolicy.BoundReceipt(payout, required: true));
        Assert.Throws<InvalidOperationException>(() => WalletWithdrawalDailyLimitPolicy.BoundReceipt(payout, required: false));
    }

    [Fact]
    public void Legacy_missing_receipt_is_allowed_only_when_enforcement_is_disabled()
    {
        var payout = PayoutWithRetry(null, null);
        Assert.Null(WalletWithdrawalDailyLimitPolicy.BoundReceipt(payout, required: false));
        Assert.Throws<InvalidOperationException>(() => WalletWithdrawalDailyLimitPolicy.BoundReceipt(payout, required: true));
    }

    [Fact]
    public void Late_old_provider_success_selects_its_attempt_without_overwriting_current_payout()
    {
        var receipt = Guid.NewGuid();
        var payout = PayoutWithRetry(receipt, receipt);
        payout.ProviderPayoutId = "new-provider-id";
        var old = payout.Attempts.Single(x => x.ProviderResponseId == "old-provider-id");
        var selected = WalletWithdrawalDailyLimitPolicy.VerifiedAttempt(payout, "old-provider-id");
        Assert.Same(old, selected);
        Assert.False(WalletWithdrawalDailyLimitPolicy.IsCurrentVerifiedAttempt(payout, selected!, "old-provider-id"));
        Assert.Equal(receipt, selected!.ComplianceDailyLimitReservationId);
        Assert.Equal("new-provider-id", payout.ProviderPayoutId);
    }

    [Fact]
    public void Current_matching_provider_success_can_update_its_payout_snapshot()
    {
        var payout = PayoutWithRetry(Guid.NewGuid(), Guid.NewGuid());
        payout.ProviderPayoutId = "new-provider-id";
        var selected = WalletWithdrawalDailyLimitPolicy.VerifiedAttempt(payout, "new-provider-id");
        Assert.NotNull(selected);
        Assert.True(WalletWithdrawalDailyLimitPolicy.IsCurrentVerifiedAttempt(payout, selected!, "new-provider-id"));
        Assert.Null(WalletWithdrawalDailyLimitPolicy.VerifiedAttempt(payout, "foreign-provider-id"));
    }

    [Fact]
    public void Ambiguous_provider_transaction_cannot_choose_an_arbitrary_attempt()
    {
        var payout = PayoutWithRetry(Guid.NewGuid(), Guid.NewGuid());
        foreach (var attempt in payout.Attempts) attempt.ProviderResponseId = "same-provider-id";
        Assert.Throws<InvalidOperationException>(() => WalletWithdrawalDailyLimitPolicy.VerifiedAttempt(payout, "same-provider-id"));
    }

    private static Payout PayoutWithRetry(Guid? original, Guid? retry)
    {
        var now = DateTime.UtcNow;
        var payout = new Payout();
        payout.Attempts.Add(new PayoutAttempt { AttemptedAt = now.AddMinutes(-1),
            ProviderResponseId = "old-provider-id", ComplianceDailyLimitReservationId = original });
        payout.Attempts.Add(new PayoutAttempt { AttemptedAt = now,
            ProviderResponseId = "new-provider-id", ComplianceDailyLimitReservationId = retry });
        return payout;
    }

    private static WalletFundingContext Context(bool business, Guid owner, Guid? profile) =>
        new(new FinancialAccount
        {
            Id = Guid.NewGuid(), OwnerId = owner,
            OwnerType = business ? FinancialAccountOwnerType.Business : FinancialAccountOwnerType.User,
            AccountType = FinancialAccountType.Customer
        }, "CA", business, owner, profile, null, "Fixture customer", null);

    private static FiatWalletWithdrawal Withdrawal() => new()
    {
        Id = Guid.NewGuid(), FinancialAccountId = Guid.NewGuid(),
        OwnerId = Guid.NewGuid(), OwnerType = FinancialAccountOwnerType.User,
        CustomerProfileId = Guid.NewGuid(), WithdrawalAmount = 100m,
        TotalWalletDebit = 100m, ExpectedRecipientAmount = 97m,
        ProviderFee = 3m, KorridorXFee = 0m, KorridorXFeePolicy = "NOT_CONFIGURED"
    };

    private static WalletWithdrawalFeePreviewDto Quote() => new(Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), "CAD", 2, 100m, 3m, 0m, "NOT_CONFIGURED", 100m, 97m, 1000m,
        new(Guid.NewGuid(), Guid.NewGuid(), "CAD", "CA", PaymentMethod.Interac,
            "Fixture destination", null, null, null, null, true, DateTime.UtcNow),
        DateTime.UtcNow, true);
}
