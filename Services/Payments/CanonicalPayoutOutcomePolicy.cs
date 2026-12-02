using KorridorX.Models.Payments;
using KorridorX.Providers.Remittance;

namespace KorridorX.Services.Payments;

public static class CanonicalPayoutOutcomePolicy
{
    public const string UnknownHoldReason = "The provider payout outcome is unconfirmed. Operations must reconcile it before another send.";

    // An HTTP exception has no execution semantics. Only a returned, identified transaction
    // can supply a terminal provider verdict; a malformed success remains an unknown outcome.
    public static void ValidateReturnedTransaction(Payout payout, RemittancePayoutResult result)
    {
        if (string.IsNullOrWhiteSpace(result.ProviderTransactionId))
            throw new InvalidOperationException("The provider returned no identified payout transaction.");
        if (result.ProviderStatus.Equals("SUCCESSFUL", StringComparison.OrdinalIgnoreCase) ||
            result.ProviderStatus.Equals("COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            if (result.Amount != payout.Amount || !string.Equals(result.CurrencyCode, payout.CurrencyCode, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The provider payout result does not match the accepted recipient amount and currency.");
        }
    }
}
