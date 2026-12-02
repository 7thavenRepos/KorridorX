using System.Reflection;
using KorridorX.Data;
using KorridorX.Models.Compliance;
using KorridorX.Models.Enums;
using KorridorX.Models.Payments;
using KorridorX.Models.Transfers;
using KorridorX.Providers.Remittance;
using KorridorX.Services.BusinessFunding;
using KorridorX.Services.Compliance;
using KorridorX.Services.Payments;
using KorridorX.Services.Transfers;
using KorridorX.Services.Wallets;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace KorridorX.Tests;

public sealed class CanonicalDailyLimitPolicyTests
{
    [Fact]
    public void Individual_financial_subject_is_profile_ID()
    {
        var profile = Guid.NewGuid();
        Assert.Equal(new(ComplianceDailyLimitSubjectType.CustomerProfile, profile, null),
            ComplianceDailyLimitTransferPolicy.Subject(new Transfer { CustomerProfileId = profile }));
    }

    [Fact]
    public void Company_allowance_is_the_selected_company_not_the_employee()
    {
        var business = Guid.NewGuid();
        Assert.Equal(new(ComplianceDailyLimitSubjectType.BusinessProfile, business, business),
            ComplianceDailyLimitTransferPolicy.Subject(new Transfer { BusinessProfileId = business, CreatedByUserId = Guid.NewGuid() }));
    }

    [Fact]
    public void Embedded_customer_keeps_its_own_subject_and_parent_tenant()
    {
        var tenant = Guid.NewGuid(); var customer = Guid.NewGuid();
        Assert.Equal(new(ComplianceDailyLimitSubjectType.BusinessCustomer, customer, tenant),
            ComplianceDailyLimitTransferPolicy.Subject(new Transfer { BusinessProfileId = tenant, BusinessCustomerId = customer }));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void Missing_or_mixed_subject_relationships_fail_closed(bool person, bool business, bool embedded)
    {
        var transfer = new Transfer { CustomerProfileId = person ? Guid.NewGuid() : null,
            BusinessProfileId = business ? Guid.NewGuid() : null, BusinessCustomerId = embedded ? Guid.NewGuid() : null };
        Assert.Throws<InvalidOperationException>(() => ComplianceDailyLimitTransferPolicy.Subject(transfer));
    }

    [Theory]
    [InlineData("operation")]
    [InlineData("subject")]
    [InlineData("currency")]
    [InlineData("principal")]
    [InlineData("kind")]
    public void Quote_revalidation_rejects_changed_prepared_identity_or_principal(string changed)
    {
        var transfer = new Transfer { CustomerProfileId = Guid.NewGuid(), SourceCurrencyCode = "CAD", SourceAmount = 25m };
        var plan = Plan(transfer);
        switch (changed)
        {
            case "operation": transfer.Id = Guid.NewGuid(); break;
            case "subject": transfer.CustomerProfileId = Guid.NewGuid(); break;
            case "currency": transfer.SourceCurrencyCode = "USD"; break;
            case "principal": transfer.SourceAmount += 1m; break;
            case "kind": plan = plan with { OperationType = ComplianceDailyLimitOperationType.EmbeddedPayout }; break;
        }
        Assert.Throws<InvalidOperationException>(() => ComplianceDailyLimitTransferPolicy.ValidatePreparation(plan, transfer));
    }

    [Fact]
    public void Fees_do_not_change_prepared_source_principal()
    {
        var transfer = new Transfer { CustomerProfileId = Guid.NewGuid(), SourceCurrencyCode = "CAD", SourceAmount = 25m };
        var plan = Plan(transfer);
        transfer.FeeAmount = 5m; transfer.TotalPayableAmount = 30m;
        ComplianceDailyLimitTransferPolicy.ValidatePreparation(plan, transfer);
    }

    [Fact]
    public void Fresh_unused_receipt_recovers_committed_authorised_retry_only_once()
    {
        var transfer = new Transfer { Status = TransferStatus.Processing };
        var payout = new Payout { TransferId = transfer.Id, Status = PayoutStatus.Pending };
        var old = new PayoutAttempt { PayoutId = payout.Id, Status = ProviderRequestStatus.Failed, ComplianceDailyLimitReservationId = Guid.NewGuid() };
        var receipt = Receipt(transfer);
        Assert.True(Eligible(transfer, payout, [old], [receipt]));
        var current = new PayoutAttempt { PayoutId = payout.Id, Status = ProviderRequestStatus.Pending, ComplianceDailyLimitReservationId = receipt.Id };
        Assert.False(Eligible(transfer, payout, [old, current], [receipt]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pending_unknown_attempt_never_resends_even_if_an_unbound_receipt_exists(bool deleted)
    {
        var transfer = new Transfer { Status = TransferStatus.Processing };
        var payout = new Payout { TransferId = transfer.Id, Status = PayoutStatus.Pending };
        var unknown = new PayoutAttempt { PayoutId = payout.Id, IsDeleted = deleted,
            Status = ProviderRequestStatus.Pending, ComplianceDailyLimitReservationId = Guid.NewGuid() };
        Assert.False(Eligible(transfer, payout, [unknown], [Receipt(transfer)]));
    }

    [Theory]
    [InlineData(ComplianceDailyLimitReservationStatus.Consumed)]
    [InlineData(ComplianceDailyLimitReservationStatus.Released)]
    public void Closed_capacity_is_not_retry_authorisation(ComplianceDailyLimitReservationStatus status)
    {
        var transfer = new Transfer { Status = TransferStatus.Processing };
        var payout = new Payout { TransferId = transfer.Id, Status = PayoutStatus.Pending };
        var old = new PayoutAttempt { PayoutId = payout.Id, Status = ProviderRequestStatus.Failed };
        var receipt = Receipt(transfer); receipt.Status = status;
        Assert.False(Eligible(transfer, payout, [old], [receipt]));
    }

    [Fact]
    public void Another_operations_receipt_cannot_authorise_a_retry()
    {
        var transfer = new Transfer { Status = TransferStatus.Processing };
        var payout = new Payout { TransferId = transfer.Id, Status = PayoutStatus.Pending };
        var old = new PayoutAttempt { PayoutId = payout.Id, Status = ProviderRequestStatus.Failed };
        var receipt = Receipt(transfer); receipt.OperationId = Guid.NewGuid();
        Assert.False(Eligible(transfer, payout, [old], [receipt]));
    }

    [Fact]
    public void Retry_queue_translates_without_opening_PostgreSQL()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Port=1;Database=query_only").Options);
        var sql = PayoutDispatchQueue.Unsubmitted(db.Transfers, db.Payouts, db.PayoutAttempts, db.ComplianceDailyLimitReservations).ToQueryString();
        Assert.Contains("ComplianceDailyLimitReservations", sql);
        Assert.Contains("ComplianceDailyLimitReservationId", sql);
        Assert.Contains("NOT EXISTS", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("SUCCESSFUL")]
    [InlineData("COMPLETED")]
    public void Success_must_match_recipient_money_not_the_funding_leg(string status)
    {
        var payout = new Payout { Amount = 200m, CurrencyCode = "NGN" };
        CanonicalPayoutOutcomePolicy.ValidateReturnedTransaction(payout, Result(status, "NGN", 200m));
        Assert.Throws<InvalidOperationException>(() => CanonicalPayoutOutcomePolicy.ValidateReturnedTransaction(payout, Result(status, "CAD", 200m)));
        Assert.Throws<InvalidOperationException>(() => CanonicalPayoutOutcomePolicy.ValidateReturnedTransaction(payout, Result(status, "NGN", 201m)));
    }

    [Fact]
    public void Unidentified_provider_failure_cannot_be_a_confirmed_nonexecution()
    {
        var payout = new Payout { Amount = 200m, CurrencyCode = "NGN" };
        var result = Result("FAILED", "NGN", 200m) with { ProviderTransactionId = "" };
        Assert.Throws<InvalidOperationException>(() => CanonicalPayoutOutcomePolicy.ValidateReturnedTransaction(payout, result));
    }

    [Fact]
    public void Trusted_evidence_is_opt_in_on_transition_context() =>
        Assert.False(new PayoutStatusTransitionContext("local").IsAuthoritativeProviderOutcome);

    [Fact]
    public void Legacy_sync_status_cannot_bypass_an_attached_capacity_receipt()
    {
        var service = new PayoutStatusService(Never<ITransferStatusService>(), Never<IBusinessFundingService>(), Never<IConsumerTransferFundingService>());
        Assert.Throws<InvalidOperationException>(() => service.ApplyTransition(new Payout(), PayoutStatus.Successful,
            new("unverified"), new PayoutAttempt { ComplianceDailyLimitReservationId = Guid.NewGuid() }));
    }

    [Fact]
    public void Omitting_attempt_argument_does_not_hide_a_budget_binding_from_sync_status()
    {
        var service = new PayoutStatusService(Never<ITransferStatusService>(), Never<IBusinessFundingService>(), Never<IConsumerTransferFundingService>());
        var payout = new Payout();
        payout.Attempts.Add(new PayoutAttempt { PayoutId = payout.Id, ComplianceDailyLimitReservationId = Guid.NewGuid() });
        Assert.Throws<InvalidOperationException>(() => service.ApplyTransition(payout, PayoutStatus.Failed, new("unverified")));
    }

    private static ComplianceDailyLimitPreparation Plan(Transfer transfer) => new(ComplianceDailyLimitTransferPolicy.Subject(transfer),
        ComplianceDailyLimitOperationType.Transfer, transfer.Id, transfer.SourceCurrencyCode, transfer.SourceAmount,
        Guid.NewGuid(), 1, Guid.NewGuid(), 1,
        new(new DateOnly(2026, 12, 1), "UTC", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc)),
        new("CAD", "USD", 1m, null, null, "fixture"));
    private static ComplianceDailyLimitReservation Receipt(Transfer transfer) => new()
    { OperationType = ComplianceDailyLimitOperationType.Transfer, OperationId = transfer.Id, Status = ComplianceDailyLimitReservationStatus.Reserved };
    private static bool Eligible(Transfer transfer, Payout payout, PayoutAttempt[] attempts, ComplianceDailyLimitReservation[] receipts) =>
        PayoutDispatchQueue.Unsubmitted(new[] { transfer }.AsQueryable(), new[] { payout }.AsQueryable(), attempts.AsQueryable(), receipts.AsQueryable()).Any();
    private static RemittancePayoutResult Result(string status, string currency, decimal amount) =>
        new("provider-transaction", "provider-reference", status, currency, amount, null, null, DateTime.UtcNow, "{}", Guid.NewGuid());
    private static T Never<T>() where T : class => DispatchProxy.Create<T, NeverCalledProxy>();
    public class NeverCalledProxy : DispatchProxy
    { protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new InvalidOperationException("No financial dependency should be called."); }
}
