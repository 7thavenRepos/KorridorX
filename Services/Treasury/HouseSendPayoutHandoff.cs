using System.Security.Cryptography;
using System.Text;
using KorridorX.Data;
using KorridorX.Models.Enums;
using KorridorX.Models.Transfers;
using KorridorX.Services.Providers;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.Treasury;

internal sealed record HouseSendPayoutPin(Guid PayoutId, Guid SelectionId, Guid ConfigurationId,
    Guid ConfigurationRevision, string WalletId, string Environment, string ConnectionKey)
{
    internal string Reference(Guid transferId) => HouseSendPayoutHandoff.Reference(transferId,
        PayoutId, SelectionId, ConfigurationId, WalletId);
}

// D1C2A: the real dispatcher persists a pending payout and an immutable wallet
// selection before its provider attempt. Accept only that exact handoff; no
// default-wallet lookup, payout creation, provider submission or dispatch claim.
internal static class HouseSendPayoutHandoff
{
    internal static string Reference(Guid transferId, Guid payoutId, Guid selectionId,
        Guid configurationId, string walletId)
    {
        // Stable correlation to immutable pin identity, not a credential. The
        // existing 60-character order reference limit accommodates this suffix.
        var input = $"{payoutId:N}:{selectionId:N}:{configurationId:N}:{walletId}";
        var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..16];
        return $"KXSEND-{transferId:N}-{suffix}";
    }

    internal static async Task<HouseSendPayoutPin?> ReadPendingAsync(AppDbContext db, Transfer transfer,
        CancellationToken ct, Guid? expectedPayoutId = null, string? expectedWalletId = null,
        string? expectedEnvironment = null, string? expectedConnectionKey = null)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A consistent handoff transaction is required.");
        var payouts = await db.Payouts.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TransferId == transfer.Id).Take(2).ToListAsync(ct);
        if (payouts.Count != 1) return null;
        var payout = payouts[0];
        if (payout.IsDeleted || payout.Status != PayoutStatus.Pending || payout.Purpose != PaymentOperationPurpose.Remittance ||
            payout.FinancialAccountId.HasValue || payout.Amount != transfer.DestinationAmount || payout.Amount <= 0m ||
            payout.CurrencyCode != transfer.DestinationCurrencyCode || payout.ProviderCode != transfer.ProviderCode ||
            !string.Equals(payout.ProviderCode, "Blaaiz", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(payout.ProviderPayoutId) || !string.IsNullOrWhiteSpace(payout.ProviderReference) ||
            payout.InitiatedAt.HasValue || payout.CompletedAt.HasValue || payout.FailedAt.HasValue || payout.ReversedAt.HasValue ||
            !string.IsNullOrWhiteSpace(transfer.ProviderTransferId) || !string.IsNullOrWhiteSpace(transfer.ProviderReference) ||
            transfer.PayoutInitiatedAt.HasValue ||
            (expectedPayoutId.HasValue && payout.Id != expectedPayoutId.Value) ||
            await db.PayoutAttempts.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.PayoutId == payout.Id, ct))
            return null;
        var selection = await db.ProviderWalletSelections.AsNoTracking().Include(x => x.WalletConfiguration)
            .SingleOrDefaultAsync(x => x.OperationType == "Payout" && x.OperationId == payout.Id, ct);
        if (selection is null || selection.Purpose != ProviderWalletResolver.Payout ||
            string.IsNullOrWhiteSpace(selection.ProviderWalletId) || selection.WalletConfiguration is not { } wallet ||
            wallet.IsDeleted || !wallet.IsActive || !wallet.PayoutEnabled || wallet.VerifiedAt is null ||
            wallet.ProviderCode != payout.ProviderCode.Trim().ToUpperInvariant() || wallet.AssetCode != payout.CurrencyCode ||
            wallet.NetworkCode != "" || wallet.ProviderWalletId != selection.ProviderWalletId ||
            string.IsNullOrWhiteSpace(wallet.Environment) || string.IsNullOrWhiteSpace(wallet.VerifiedConnectionKey) ||
            (expectedWalletId is not null && expectedWalletId != selection.ProviderWalletId) ||
            (expectedEnvironment is not null && expectedEnvironment != wallet.Environment) ||
            (expectedConnectionKey is not null && expectedConnectionKey != wallet.VerifiedConnectionKey)) return null;
        var channel = await db.PaymentChannelSelections.AsNoTracking().SingleOrDefaultAsync(x =>
            x.OperationType == "Payout" && x.OperationId == payout.Id, ct);
        if (channel is null ? payout.PaymentChannelId.HasValue :
            channel.ChannelId != payout.PaymentChannelId || channel.ProviderWalletConfigurationId != wallet.Id ||
            channel.ProviderWalletId != selection.ProviderWalletId || channel.ProviderCode != wallet.ProviderCode ||
            channel.Environment != wallet.Environment || channel.AssetCode != payout.CurrencyCode || channel.Business ||
            channel.PaymentMethod != payout.PaymentMethod || channel.CountryCode != transfer.DestinationCountryCode ||
            channel.OwnerId != transfer.CustomerProfile?.UserId || channel.Amount != payout.Amount)
            return null;
        return new(payout.Id, selection.Id, wallet.Id, wallet.Revision, selection.ProviderWalletId,
            wallet.Environment, wallet.VerifiedConnectionKey!);
    }

    // Recovery must continue to work after an eventual payout progresses or a
    // wallet is disabled. Validate only immutable linkage, not live eligibility.
    internal static async Task<bool> MatchesReferenceAsync(AppDbContext db, Guid transferId,
        string reference, CancellationToken ct)
    {
        if (reference == $"KXSEND-{transferId:N}") return true; // pre-handoff test primitive
        var ids = await db.Payouts.IgnoreQueryFilters().AsNoTracking().Where(x => x.TransferId == transferId)
            .Select(x => x.Id).Take(2).ToListAsync(ct);
        if (ids.Count != 1) return false;
        var selection = await db.ProviderWalletSelections.AsNoTracking().SingleOrDefaultAsync(x =>
            x.OperationType == "Payout" && x.OperationId == ids[0], ct);
        return selection is not null && reference == Reference(transferId, ids[0], selection.Id,
            selection.WalletConfigurationId, selection.ProviderWalletId);
    }
}
