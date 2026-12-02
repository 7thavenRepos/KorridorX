using KorridorX.Dtos.WalletWithdrawals;
using KorridorX.Models.Enums;
using KorridorX.Models.Payments;
using KorridorX.Models.WalletWithdrawals;
using KorridorX.Services.PaymentChannels;

namespace KorridorX.Services.WalletWithdrawals;

// Wallet ownership uses login IDs for individuals; compliance capacity uses
// profile IDs. Keep that distinction and the inclusive withdrawal fee contract
// explicit at both acceptance and the durable provider-claim boundary.
public static class WalletWithdrawalDailyLimitPolicy
{
    public static (ComplianceDailyLimitSubjectType SubjectType, Guid SubjectId) Subject(
        WalletFundingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.OwnerId == Guid.Empty || context.Wallet.OwnerId != context.OwnerId ||
            context.Wallet.AccountType != FinancialAccountType.Customer)
            throw InvalidSubject();

        if (context.Business)
        {
            if (context.Wallet.OwnerType != FinancialAccountOwnerType.Business ||
                context.CustomerProfileId.HasValue)
                throw InvalidSubject();
            return (ComplianceDailyLimitSubjectType.BusinessProfile, context.OwnerId);
        }

        if (context.Wallet.OwnerType != FinancialAccountOwnerType.User ||
            context.CustomerProfileId is not Guid profileId || profileId == Guid.Empty)
            throw InvalidSubject();
        return (ComplianceDailyLimitSubjectType.CustomerProfile, profileId);
    }

    public static (ComplianceDailyLimitSubjectType SubjectType, Guid SubjectId) Subject(
        FiatWalletWithdrawal withdrawal)
    {
        ArgumentNullException.ThrowIfNull(withdrawal);
        if (withdrawal.OwnerId == Guid.Empty || withdrawal.FinancialAccountId == Guid.Empty)
            throw InvalidSubject();
        if (withdrawal.OwnerType == FinancialAccountOwnerType.Business &&
            withdrawal.BusinessProfileId == withdrawal.OwnerId &&
            withdrawal.CustomerProfileId is null)
            return (ComplianceDailyLimitSubjectType.BusinessProfile, withdrawal.OwnerId);
        if (withdrawal.OwnerType == FinancialAccountOwnerType.User &&
            withdrawal.BusinessProfileId is null &&
            withdrawal.CustomerProfileId is Guid profileId && profileId != Guid.Empty)
            return (ComplianceDailyLimitSubjectType.CustomerProfile, profileId);
        throw InvalidSubject();
    }

    public static decimal Principal(WalletWithdrawalFeePreviewDto quote)
    {
        ArgumentNullException.ThrowIfNull(quote);
        return Principal(quote.WithdrawalAmount, quote.TotalWalletDebit,
            quote.ExpectedRecipientAmount, quote.ProviderFee, quote.KorridorXFee,
            quote.KorridorXFeePolicy);
    }

    public static decimal Principal(FiatWalletWithdrawal withdrawal)
    {
        ArgumentNullException.ThrowIfNull(withdrawal);
        return Principal(withdrawal.WithdrawalAmount, withdrawal.TotalWalletDebit,
            withdrawal.ExpectedRecipientAmount, withdrawal.ProviderFee,
            withdrawal.KorridorXFee, withdrawal.KorridorXFeePolicy);
    }

    public static Guid? BoundReceipt(Payout payout, bool required)
    {
        ArgumentNullException.ThrowIfNull(payout);
        var ids = payout.Attempts.Select(x => x.ComplianceDailyLimitReservationId).Distinct().ToArray();
        if (ids.Length > 1)
            throw new InvalidOperationException("Withdrawal payout attempts have inconsistent capacity bindings.");
        var receiptId = ids.SingleOrDefault();
        if (receiptId == Guid.Empty || required && receiptId is null)
            throw new InvalidOperationException("The withdrawal payout is missing its original capacity binding.");
        return receiptId;
    }

    public static PayoutAttempt? VerifiedAttempt(Payout payout, string providerTransactionId)
    {
        ArgumentNullException.ThrowIfNull(payout);
        if (string.IsNullOrWhiteSpace(providerTransactionId)) return null;
        var matches = payout.Attempts.Where(x => x.ProviderResponseId == providerTransactionId).ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException("The provider transaction is bound to multiple withdrawal attempts.");
        if (matches.Length == 1) return matches[0];
        var current = CurrentAttempt(payout);
        return current is not null &&
            (string.IsNullOrWhiteSpace(payout.ProviderPayoutId) || payout.ProviderPayoutId == providerTransactionId) &&
            (string.IsNullOrWhiteSpace(current.ProviderResponseId) || current.ProviderResponseId == providerTransactionId)
            ? current : null;
    }

    public static bool IsCurrentVerifiedAttempt(Payout payout, PayoutAttempt attempt, string providerTransactionId) =>
        CurrentAttempt(payout)?.Id == attempt.Id &&
        (string.IsNullOrWhiteSpace(payout.ProviderPayoutId) || payout.ProviderPayoutId == providerTransactionId) &&
        (string.IsNullOrWhiteSpace(attempt.ProviderResponseId) || attempt.ProviderResponseId == providerTransactionId);

    private static PayoutAttempt? CurrentAttempt(Payout payout) =>
        payout.Attempts.OrderByDescending(x => x.AttemptedAt).ThenByDescending(x => x.Id).FirstOrDefault();

    private static decimal Principal(decimal inclusiveAmount, decimal walletDebit,
        decimal recipientAmount, decimal providerFee, decimal korridorXFee, string feePolicy)
    {
        if (inclusiveAmount <= 0m || walletDebit != inclusiveAmount || recipientAmount <= 0m ||
            providerFee < 0m || korridorXFee != 0m || feePolicy != "NOT_CONFIGURED" ||
            inclusiveAmount - providerFee != recipientAmount)
            throw new InvalidOperationException("The withdrawal principal and fees do not reconcile.");
        return recipientAmount;
    }

    private static InvalidOperationException InvalidSubject() =>
        new("The withdrawal financial owner does not identify a valid compliance subject.");
}
