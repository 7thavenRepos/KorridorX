using KorridorX.Models.Payments;

namespace KorridorX.Services.Payments;

public static class PayoutAttemptCorrelationPolicy
{
    // A budgeted provider result must identify the actual dispatch attempt.
    // A current payout's mutable provider ID is never a substitute for an old
    // attempt's immutable receipt after a retry.
    public static PayoutAttempt? Resolve(Payout payout, string? providerTransactionId, string? providerReference)
    {
        ArgumentNullException.ThrowIfNull(payout);
        var id = providerTransactionId;
        if (string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(providerReference) &&
            string.Equals(providerReference, payout.ProviderReference, StringComparison.Ordinal))
            id = payout.ProviderPayoutId;
        if (!string.IsNullOrWhiteSpace(id))
        {
            var matches = payout.Attempts.Where(x => !x.IsDeleted &&
                string.Equals(x.ProviderResponseId, id, StringComparison.Ordinal)).Take(2).ToArray();
            if (matches.Length > 1)
                throw new InvalidOperationException("The provider result has ambiguous dispatch-attempt ownership.");
            if (matches.Length == 1) return matches[0];
        }
        if (payout.Attempts.Any(x => x.ComplianceDailyLimitReservationId.HasValue))
            throw new InvalidOperationException("The provider result requires exact dispatch-attempt reconciliation.");
        // Existing unbudgeted history retains its prior compatibility behavior.
        return payout.Attempts.Where(x => !x.IsDeleted).OrderByDescending(x => x.AttemptedAt)
            .ThenByDescending(x => x.Id).FirstOrDefault();
    }

    public static bool IsCurrentProviderResult(Payout payout, PayoutAttempt? attempt, string? providerTransactionId)
    {
        ArgumentNullException.ThrowIfNull(payout);
        if (attempt is not null && payout.Attempts.OrderByDescending(x => x.AttemptedAt)
            .ThenByDescending(x => x.Id).FirstOrDefault()?.Id != attempt.Id)
            return false;
        return string.IsNullOrWhiteSpace(payout.ProviderPayoutId) ||
            !string.IsNullOrWhiteSpace(providerTransactionId) &&
            string.Equals(payout.ProviderPayoutId, providerTransactionId, StringComparison.Ordinal);
    }
}
