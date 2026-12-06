using System.Globalization;
using KorridorX.Models.Enums;
using KorridorX.Models.Transfers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace KorridorX.Services.Treasury;

// No default currency pair, amount cap or cost assumption. Disabling new routing
// leaves the economics policy available for draining already-settled house orders.
public sealed record HouseSendDispatchPolicy(bool NewOrdersEnabled, decimal MaximumSourceAmount,
    decimal EstimatedAdditionalCost, decimal MinimumBenefit, decimal PayoutFeeAllowance)
{
    public static HouseSendDispatchPolicy? Read(IConfiguration configuration, Transfer transfer, string environment)
    {
        var section = configuration.GetSection("HouseSendRouting");
        if (transfer.TransferType != TransferType.ConsumerToConsumer || transfer.BusinessProfileId.HasValue ||
            transfer.BusinessCustomerId.HasValue || !transfer.CustomerProfileId.HasValue ||
            !string.Equals(transfer.ProviderCode, "Blaaiz", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(environment) || section["Environment"] != environment ||
            string.IsNullOrWhiteSpace(transfer.SourceCurrencyCode) || string.IsNullOrWhiteSpace(transfer.DestinationCurrencyCode) ||
            transfer.SourceCurrencyCode == transfer.DestinationCurrencyCode || transfer.SourceAmount <= 0m ||
            section["SourceCurrency"] != transfer.SourceCurrencyCode || section["DestinationCurrency"] != transfer.DestinationCurrencyCode ||
            !ReadDecimal("MaximumSourceAmount", out var maximum) || maximum <= 0m ||
            !ReadDecimal("EstimatedAdditionalCost", out var cost) || cost < 0m ||
            !ReadDecimal("MinimumBenefit", out var benefit) || benefit <= 0m ||
            !ReadDecimal("PayoutFeeAllowance", out var fee) || fee < 0m || cost < fee)
            return null;
        return new(IsTrue(section["Enabled"]) && IsTrue(configuration["MarketplaceMaintenance:Enabled"]),
            maximum, cost, benefit, fee);

        bool ReadDecimal(string key, out decimal value) => decimal.TryParse(section[key],
            NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        static bool IsTrue(string? value) => bool.TryParse(value, out var result) && result;
    }

    public bool CanStart(Transfer transfer, string source) => NewOrdersEnabled &&
        string.Equals(source, "System", StringComparison.Ordinal) && transfer.Status == TransferStatus.PaymentReceived &&
        !transfer.IsComplianceHold && !transfer.IsOperationalHold && transfer.RiskDecision == RiskDecision.Allow &&
        transfer.SourceAmount > 0m && transfer.SourceAmount <= MaximumSourceAmount;
}

// Routing may perform a house trade, never a provider payout. A fresh scope is
// essential: the dispatcher's tracked Transfer/Payout cannot be cleared by the
// coordinator. The final payout claim independently re-reads the durable order.
public sealed class HouseSendDispatchRouter(IServiceScopeFactory scopes, IConfiguration configuration)
{
    internal HouseSendDispatchPolicy? Policy(Transfer transfer, string environment) =>
        HouseSendDispatchPolicy.Read(configuration, transfer, environment);

    internal async Task ExecuteAsync(Transfer transfer, Guid payoutId, string source, string walletId,
        string environment, string connectionKey, CancellationToken ct)
    {
        var policy = Policy(transfer, environment);
        if (policy is null || !policy.CanStart(transfer, source)) return;
        await using var scope = scopes.CreateAsyncScope();
        var coordinator = scope.ServiceProvider.GetRequiredService<HouseSendRoutingCoordinator>();
        // The coordinator's outcome is deliberately not a payout authorization.
        // Existing partial/pending/uncertain exposure is handled by the claim fence.
        await coordinator.ExecutePinnedAsync(transfer.Id, payoutId, walletId, environment, connectionKey,
            policy.EstimatedAdditionalCost, policy.MinimumBenefit, policy.PayoutFeeAllowance, ct);
    }
}
