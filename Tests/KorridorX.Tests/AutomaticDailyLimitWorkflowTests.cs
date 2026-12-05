using KorridorX.Configuration;
using KorridorX.Controllers;
using KorridorX.Data;
using KorridorX.Dtos.Compliance;
using KorridorX.Exceptions;
using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using KorridorX.Models.EmbeddedFinance;
using KorridorX.Models.Enums;
using KorridorX.Models.Fx;
using KorridorX.Models.Identity;
using KorridorX.Models.Lookups;
using KorridorX.Providers.Fx;
using KorridorX.Services.Audit;
using KorridorX.Services.Compliance;
using KorridorX.Services.Fx;
using KorridorX.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace KorridorX.Tests;

// The normal disposable PostgreSQL RC fixture applies the complete migration
// chain. All identities below are synthetic; no provider or price HTTP calls.
[Collection(ReleaseCandidateDatabaseCollection.Name)]
public sealed class AutomaticDailyLimitWorkflowTests(ReleaseCandidateDatabaseFixture fixture) : IAsyncLifetime
{
    private readonly ManualClock clock = new(new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc));
    private readonly List<Guid> jurisdictions = [];
    private Guid actor;
    private Guid jurisdiction;
    private readonly IOptions<ComplianceDailyLimitOptions> options = Options.Create(new ComplianceDailyLimitOptions { IsEnabled = true });
    private AppDbContext Db() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(DatabaseIntegrationTestEnvironment.ConnectionString).Options);
    private AuditService Audit(AppDbContext db) => new(db, new HttpContextAccessor());
    private OutboundFundsRestrictionService Restrictions(AppDbContext db) => new(db, Audit(db), NullLogger<OutboundFundsRestrictionService>.Instance);
    private AdminDailyLimitService Admin(AppDbContext db) => new(db, Audit(db), options, clock);
    private ComplianceDailyLimitService Engine(AppDbContext db) => new(db, options,
        new ComplianceDailyLimitValuationProvider(db, new NoNetworkFx(), Array.Empty<IFxRateProvider>(), options),
        new ComplianceGateService(db), Restrictions(db), clock);

    public async Task InitializeAsync()
    {
        _ = fixture;
        if (!DatabaseIntegrationTestEnvironment.IsConfigured) return;
        await using var db = Db();
        foreach (var code in new[] { "ZA", "FR" })
        {
            var country = await db.Countries.FindAsync(code);
            if (country is null) db.Countries.Add(new Country { Code = code, Name = "Synthetic " + code, IsSupported = true });
            else country.IsSupported = true;
        }
        var usd = await db.Assets.FindAsync("USD");
        if (usd is null) db.Assets.Add(new Asset { Code = "USD", Name = "US dollar", Type = AssetType.Fiat, DecimalPlaces = 2, IsSupported = true });
        else usd.IsSupported = true;
        actor = User(db).Id;
        await db.SaveChangesAsync();
        jurisdiction = await Jurisdiction(db, "ZA", "Africa/Lagos");
    }
    public async Task DisposeAsync()
    {
        if (!DatabaseIntegrationTestEnvironment.IsConfigured) return;
        await using var db = Db();
        // Deactivate only this test's synthetic jurisdictions. Preserve ledger,
        // exclusion and audit history for the assertions and following tests.
        await db.ComplianceJurisdictions.Where(x => jurisdictions.Contains(x.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false));
    }

    [DatabaseIntegrationFact]
    public async Task Global_defaults_cover_new_people_without_assignment_rows_and_budgets_are_independent()
    {
        var first = await Person(); var second = await Person();
        await Accept(first, 4000); await Accept(second, 4000);
        await Code("DAILY_LIMIT_EXCEEDED", () => Accept(first, 1001));
        await Accept(first, 1000);
        await using var db = Db();
        Assert.False(await db.ComplianceDailyLimitSubjectAssignments.AnyAsync(x => x.SubjectId == first.SubjectId || x.SubjectId == second.SubjectId));
        Assert.False(await db.ComplianceDailyLimitExclusions.AnyAsync(x => x.SubjectId == first.SubjectId || x.SubjectId == second.SubjectId));
        var rows = await db.ComplianceDailyLimitUsages.Where(x => x.SubjectId == first.SubjectId || x.SubjectId == second.SubjectId).ToListAsync();
        Assert.Equal(2, rows.Count); Assert.All(rows, x => Assert.Equal(jurisdiction, x.JurisdictionId));
    }

    [DatabaseIntegrationFact]
    public async Task Company_has_one_shared_10000_budget_across_actors_and_operation_channels()
    {
        var company = await Company();
        await Accept(company, 7000);
        await using var db = Db(); var staff = User(db).Id; await db.SaveChangesAsync();
        await Accept(company, 3000, staff, ComplianceDailyLimitOperationType.FiatWithdrawal);
        await Code("DAILY_LIMIT_EXCEEDED", () => Accept(company, 1, staff));
        var usage = await db.ComplianceDailyLimitUsages.SingleAsync(x => x.SubjectId == company.SubjectId);
        Assert.Equal(10000m, usage.ReservedAmount); Assert.Equal(company.SubjectId, usage.TenantBusinessProfileId);
    }

    [DatabaseIntegrationFact]
    public async Task Legacy_manual_assignments_do_not_gate_global_defaults_or_become_exclusions()
    {
        var person = await Person();
        await using (var db = Db())
        {
            db.ComplianceDailyLimitSubjectAssignments.Add(new() { SubjectType = person.SubjectType, SubjectId = person.SubjectId,
                CustomerType = CustomerType.Individual, JurisdictionId = jurisdiction, IsActive = false });
            await db.SaveChangesAsync();
        }
        await Accept(person, 5000); await Code("DAILY_LIMIT_EXCEEDED", () => Accept(person, 1));
        await using var check = Db();
        Assert.False(await check.ComplianceDailyLimitExclusions.AnyAsync(x => x.SubjectId == person.SubjectId));
        Assert.False((await check.ComplianceDailyLimitSubjectAssignments.SingleAsync(x => x.SubjectId == person.SubjectId)).IsActive);
    }

    [DatabaseIntegrationFact]
    public async Task Exact_email_search_handles_case_and_plus_addresses_and_add_remove_are_revisioned()
    {
        var person = await Person(); await using var db = Db(); var profile = await db.CustomerProfiles.AsNoTracking().SingleAsync(x => x.Id == person.SubjectId);
        var api = Admin(db); var result = Assert.Single(await api.SearchExclusionCustomersAsync("  " + profile.Email!.ToUpperInvariant() + "  "));
        Assert.Equal(person.SubjectId, result.SubjectId); Assert.False(result.IsExcluded);
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.SearchExclusionCustomersAsync("partial"));
        var added = await api.AddExclusionAsync(actor, new(person.SubjectType, person.SubjectId, result.ExclusionRevision));
        Assert.True(added.IsActive);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => api.RemoveExclusionAsync(actor, added.Id, new(0)));
        var removed = await api.RemoveExclusionAsync(actor, added.Id, new(added.Revision));
        Assert.False(removed.IsActive); Assert.True(removed.Revision > added.Revision);
        var readded = await api.AddExclusionAsync(actor, new(person.SubjectType, person.SubjectId, removed.Revision));
        Assert.Equal(added.Id, readded.Id); Assert.True(readded.IsActive);
        var page = await api.GetExclusionsAsync(true, 1, 20); Assert.Contains(page.Items, x => x.Id == added.Id);
        var company = await Company(); var business = await db.BusinessProfiles.AsNoTracking().SingleAsync(x => x.Id == company.SubjectId);
        var businessMatch = Assert.Single(await api.SearchExclusionCustomersAsync(business.ContactEmail!.ToUpperInvariant()));
        Assert.Equal(company.SubjectId, businessMatch.SubjectId); Assert.Equal(company.SubjectId, businessMatch.TenantBusinessProfileId);
    }

    [DatabaseIntegrationFact]
    public async Task Exclusion_bypasses_only_cap_and_removal_counts_recorded_spending_without_reset()
    {
        var person = await Person(); var exclusion = await Exclude(person);
        var receipt = await Accept(person, 6000);
        await using (var db = Db())
        {
            await using var tx = await db.Database.BeginTransactionAsync(); await Engine(db).ConsumeAsync(receipt.ReservationId, actor); await tx.CommitAsync();
        }
        await using (var db = Db())
        {
            var user = (await db.CustomerProfiles.SingleAsync(x => x.Id == person.SubjectId)).UserId;
            var budget = await new CustomerDailyBudgetService(db, null!, options, clock).GetPersonalAsync(user);
            Assert.True(budget.IsExcluded); Assert.Equal("Excluded", budget.Status); Assert.Null(budget.DailyLimit); Assert.Null(budget.RemainingAmount);
            Assert.Equal(6000m, decimal.Parse(budget.ConsumedAmount!, System.Globalization.CultureInfo.InvariantCulture));
        }
        await Remove(exclusion);
        await Code("DAILY_LIMIT_EXCEEDED", () => Accept(person, 1));
        await using var check = Db(); var row = await check.ComplianceDailyLimitUsages.SingleAsync(x => x.SubjectId == person.SubjectId);
        Assert.Equal(6000m, row.ConsumedAmount); Assert.Equal(0m, row.ReservedAmount);
        Assert.Equal(exclusion.Id, (await check.ComplianceDailyLimitReservations.SingleAsync(x => x.Id == receipt.ReservationId)).ExclusionId);
    }

    [DatabaseIntegrationFact]
    public async Task Exclusions_never_bypass_kyc_kyb_or_outbound_restrictions()
    {
        var person = await Person(); await Exclude(person);
        await using (var db = Db()) {var p = await db.CustomerProfiles.SingleAsync(x => x.Id == person.SubjectId); p.KycStatus = KycStatus.NotStarted; await db.SaveChangesAsync();}
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare(person, 1));
        var company = await Company(); await Exclude(company);
        await using (var db = Db()) {var b = await db.BusinessProfiles.SingleAsync(x => x.Id == company.SubjectId); b.KybStatus = KybStatus.NotStarted; await db.SaveChangesAsync();}
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare(company, 1));
        var restricted = await Person(); await Exclude(restricted);
        await using (var db = Db())
        {
            var user = (await db.CustomerProfiles.SingleAsync(x => x.Id == restricted.SubjectId)).UserId;
            await Restrictions(db).ApplyAsync(new() { SubjectType = OutboundFundsRestrictionSubjectType.User, SubjectId = user,
                Source = OutboundFundsRestrictionSource.ComplianceReview, InternalReason = "Synthetic blocking review", ExternalReference = "synthetic-auto-only" }, actor);
        }
        await Assert.ThrowsAnyAsync<Exception>(() => Prepare(restricted, 1));
        await using var check = Db(); Assert.False(await check.ComplianceDailyLimitUsages.AnyAsync(x => x.SubjectId == restricted.SubjectId));
    }

    [DatabaseIntegrationFact]
    public async Task Add_or_remove_between_preparation_and_acceptance_requires_retry()
    {
        var person = await Person(); var beforeAdd = await Prepare(person, 1); var e = await Exclude(person);
        await Code("DAILY_LIMIT_EXCLUSION_CHANGED_RETRY", () => Reserve(beforeAdd));
        var beforeRemove = await Prepare(person, 6000); await Remove(e);
        await Code("DAILY_LIMIT_EXCLUSION_CHANGED_RETRY", () => Reserve(beforeRemove));
        await Code("DAILY_LIMIT_EXCEEDED", () => Accept(person, 6000));
    }

    [DatabaseIntegrationFact]
    public async Task Accepted_exempt_receipt_survives_removal_and_retries_do_not_duplicate_usage()
    {
        var person = await Person(); var e = await Exclude(person); var p = await Prepare(person, 6000); var receipt = await Reserve(p); await Remove(e);
        await using var db = Db(); await using var tx = await db.Database.BeginTransactionAsync();
        var accepted = await Engine(db).EnsureReservedAsync(p.OperationType, p.OperationId, person, "USD", 6000);
        Assert.Equal(receipt.ReservationId, accepted!.ReservationId); await tx.CommitAsync();
        var retry = await Prepare(person, 6000, p.OperationId); var same = await Reserve(retry);
        Assert.Equal(receipt.ReservationId, same.ReservationId);
        Assert.Equal(6000m, (await db.ComplianceDailyLimitUsages.AsNoTracking().SingleAsync(x => x.SubjectId == person.SubjectId)).ReservedAmount);
    }

    [DatabaseIntegrationFact]
    public async Task Concurrent_same_subject_acceptances_cannot_overspend_global_cap()
    {
        var person = await Person(); var p1 = await Prepare(person, 3000); var p2 = await Prepare(person, 3000);
        async Task<bool> Attempt(ComplianceDailyLimitPreparation p) {try {await Reserve(p); return true;} catch (ComplianceLimitExceededException e) when (e.Code == "DAILY_LIMIT_EXCEEDED") {return false;}}
        var results = await Task.WhenAll(Attempt(p1), Attempt(p2)); Assert.Single(results, x => x);
        await using var db = Db(); Assert.Equal(3000m, (await db.ComplianceDailyLimitUsages.SingleAsync(x => x.SubjectId == person.SubjectId)).ReservedAmount);
    }

    [DatabaseIntegrationFact]
    public async Task Midnight_opens_next_jurisdiction_day_without_any_customer_policy_write()
    {
        var person = await Person(); clock.Now = new(2026, 12, 4, 22, 59, 59, DateTimeKind.Utc); await Accept(person, 5000);
        await Code("DAILY_LIMIT_EXCEEDED", () => Accept(person, 1));
        clock.Now = new(2026, 12, 4, 23, 0, 0, DateTimeKind.Utc); await Accept(person, 5000);
        await using var db = Db(); var days = await db.ComplianceDailyLimitUsages.Where(x => x.SubjectId == person.SubjectId).OrderBy(x => x.UsageDate).ToListAsync();
        Assert.Equal(2, days.Count); Assert.Equal(days[0].WindowEndUtc, days[1].WindowStartUtc);
    }

    [DatabaseIntegrationFact]
    public async Task Unknown_or_ambiguous_profile_jurisdiction_fails_closed_even_if_excluded()
    {
        var person = await Person(); await Exclude(person);
        await using (var db = Db()) {var p = await db.CustomerProfiles.SingleAsync(x => x.Id == person.SubjectId); p.CountryCode = "FR"; await db.SaveChangesAsync();}
        await Code("DAILY_LIMIT_JURISDICTION_REQUIRED", () => Prepare(person, 1));
        await using (var db = Db()) {await Jurisdiction(db, "FR", "Europe/Paris"); await Jurisdiction(db, "FR", "Europe/Paris");}
        await Code("DAILY_LIMIT_JURISDICTION_AMBIGUOUS", () => Prepare(person, 1));
    }

    [DatabaseIntegrationFact]
    public async Task Profile_country_changes_cannot_mint_another_open_day_or_accept_a_stale_preparation()
    {
        var person = await Person(); var prepared = await Prepare(person, 100);
        await using (var db = Db()) {await Jurisdiction(db, "FR", "Europe/Paris"); var p = await db.CustomerProfiles.SingleAsync(x => x.Id == person.SubjectId); p.CountryCode = "FR"; await db.SaveChangesAsync();}
        await Code("DAILY_LIMIT_PROFILE_OR_JURISDICTION_CHANGED_RETRY", () => Reserve(prepared));
        await using (var db = Db()) {var p = await db.CustomerProfiles.SingleAsync(x => x.Id == person.SubjectId); p.CountryCode = "ZA"; await db.SaveChangesAsync();}
        await Accept(person, 100);
        await using (var db = Db()) {var p = await db.CustomerProfiles.SingleAsync(x => x.Id == person.SubjectId); p.CountryCode = "FR"; await db.SaveChangesAsync();}
        await Assert.ThrowsAsync<ComplianceLimitExceededException>(() => Prepare(person, 1));
        await using var check = Db(); Assert.Single(await check.ComplianceDailyLimitUsages.Where(x => x.SubjectId == person.SubjectId).ToListAsync());
    }

    [DatabaseIntegrationFact]
    public async Task Embedded_classification_uses_verified_provider_type_and_exclusion_is_tenant_bound()
    {
        var company = await Company(); ComplianceDailyLimitSubjectKey embedded;
        await using (var db = Db())
        {
            var customer = new BusinessCustomer { BusinessProfileId = company.SubjectId, ExternalReference = Guid.NewGuid().ToString(), DisplayName = "Synthetic embedded", Email = "embedded+" + Guid.NewGuid().ToString("N") + "@example.invalid", CountryCode = "ZA", Status = BusinessCustomerStatus.Active, MetadataJson = "{\"type\":\"business\"}" };
            db.BusinessCustomers.Add(customer);
            db.ProviderCustomers.Add(new() { BusinessCustomerId = customer.Id, ProviderCode = ProviderCode.Blaaiz, ProviderCustomerId = customer.Id.ToString(), ProviderStatus = "VERIFIED", MetadataJson = "{\"data\":{\"id\":\"" + customer.Id + "\",\"type\":\"individual\"}}" });
            await db.SaveChangesAsync(); embedded = new(ComplianceDailyLimitSubjectType.BusinessCustomer, customer.Id, company.SubjectId);
        }
        await Accept(embedded, 5000); await Code("DAILY_LIMIT_EXCEEDED", () => Accept(embedded, 1));
        await Exclude(embedded); await Accept(embedded, 1);
        await Code("DAILY_LIMIT_EMBEDDED_SUBJECT_REQUIRES_REVIEW", () => Prepare(embedded with { TenantBusinessProfileId = Guid.NewGuid() }, 1));
        await using var check = Db(); Assert.Equal(CustomerType.Individual, (await check.ComplianceDailyLimitUsages.SingleAsync(x => x.SubjectId == embedded.SubjectId)).CustomerType);
    }

    [Fact]
    public void Manual_assignment_endpoints_are_retired_and_exclusion_requests_cannot_choose_tenant_or_amount()
    {
        var c = new AdminDailyLimitsController(null!);
        Assert.Equal(410, Assert.IsType<ObjectResult>(c.Assign()).StatusCode);
        Assert.Equal(410, Assert.IsType<ObjectResult>(c.Assignments()).StatusCode);
        var fields = typeof(AddDailyLimitExclusionRequest).GetProperties().Select(x => x.Name).Order().ToArray();
        Assert.Equal(new[] { "ExpectedRevision", "SubjectId", "SubjectType" }, fields);
    }

    private static ApplicationUser User(AppDbContext db)
    {
        var email = "auto+" + Guid.NewGuid().ToString("N") + "@example.invalid";
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(), UserType = UserType.Consumer };
        db.Users.Add(user); return user;
    }
    private async Task<Guid> Jurisdiction(AppDbContext db, string country, string zone)
    {
        var j = new ComplianceJurisdiction { Code = "AUTO-" + Guid.NewGuid().ToString("N"), Name = "Synthetic automatic policy", CountryCode = country, TimeZoneId = zone, IsActive = true };
        db.ComplianceJurisdictions.Add(j); jurisdictions.Add(j.Id);
        foreach (var type in new[] { CustomerType.Individual, CustomerType.Business })
            db.ComplianceDailyLimitPolicyVersions.Add(new() { JurisdictionId = j.Id, CustomerType = type, ReferenceCurrencyCode = "USD", DailyLimit = type == CustomerType.Individual ? 5000 : 10000, TimeZoneId = zone,
                EffectiveFromUtc = ComplianceDailyLimitCalendar.GetWindow(clock.Now.AddDays(-1), zone).WindowStartUtc, Status = ComplianceDailyLimitPolicyStatus.Published, PublishedAtUtc = clock.Now.AddDays(-2), PublishedByUserId = actor });
        await db.SaveChangesAsync(); return j.Id;
    }
    private async Task<ComplianceDailyLimitSubjectKey> Person()
    {
        await using var db = Db(); var user = User(db);
        var p = new CustomerProfile { UserId = user.Id, FirstName = "Synthetic", LastName = "Individual", Email = user.Email, CountryCode = "ZA", KycStatus = KycStatus.Approved };
        db.CustomerProfiles.Add(p); db.KycProfiles.Add(new() { CustomerProfileId = p.Id, Status = KycStatus.Approved, ApprovedAt = clock.Now.AddDays(-1) });
        db.ProviderCustomers.Add(new() { CustomerProfileId = p.Id, ProviderCode = ProviderCode.Blaaiz, ProviderCustomerId = p.Id.ToString(), ProviderStatus = "VERIFIED" }); await db.SaveChangesAsync();
        return new(ComplianceDailyLimitSubjectType.CustomerProfile, p.Id, null);
    }
    private async Task<ComplianceDailyLimitSubjectKey> Company()
    {
        await using var db = Db(); var user = User(db); var b = new BusinessProfile { OwnerUserId = user.Id, BusinessName = "Synthetic company", ContactEmail = user.Email, CountryCode = "ZA", KybStatus = KybStatus.Approved };
        db.BusinessProfiles.Add(b); db.BusinessKybApplications.Add(new() { BusinessProfileId = b.Id, Status = KybStatus.Approved, ReviewedAt = clock.Now.AddDays(-1) });
        db.ProviderCustomers.Add(new() { BusinessProfileId = b.Id, ProviderCode = ProviderCode.Blaaiz, ProviderCustomerId = b.Id.ToString(), ProviderStatus = "VERIFIED" }); await db.SaveChangesAsync();
        return new(ComplianceDailyLimitSubjectType.BusinessProfile, b.Id, b.Id);
    }
    private async Task<ComplianceDailyLimitPreparation> Prepare(ComplianceDailyLimitSubjectKey subject, decimal amount, Guid? operation = null, ComplianceDailyLimitOperationType type = ComplianceDailyLimitOperationType.Transfer)
    {await using var db = Db(); return (await Engine(db).PrepareAsync(subject, type, operation ?? Guid.NewGuid(), "USD", amount))!;}
    private async Task<ComplianceDailyLimitReservationReceipt> Reserve(ComplianceDailyLimitPreparation preparation, Guid? user = null)
    {await using var db = Db(); await using var tx = await db.Database.BeginTransactionAsync(); var r = (await Engine(db).ReserveAsync(preparation, user ?? actor))!; await tx.CommitAsync(); return r;}
    private async Task<ComplianceDailyLimitReservationReceipt> Accept(ComplianceDailyLimitSubjectKey subject, decimal amount, Guid? user = null, ComplianceDailyLimitOperationType type = ComplianceDailyLimitOperationType.Transfer)
        => await Reserve(await Prepare(subject, amount, type: type), user);
    private async Task<AdminDailyLimitExclusionDto> Exclude(ComplianceDailyLimitSubjectKey subject)
    {await using var db = Db(); return await Admin(db).AddExclusionAsync(actor, new(subject.SubjectType, subject.SubjectId, 0));}
    private async Task Remove(AdminDailyLimitExclusionDto row)
    {await using var db = Db(); await Admin(db).RemoveExclusionAsync(actor, row.Id, new(row.Revision));}
    private static async Task Code(string code, Func<Task> action) => Assert.Equal(code, (await Assert.ThrowsAsync<ComplianceLimitExceededException>(action)).Code);
    private sealed class ManualClock(DateTime now) : TimeProvider { public DateTime Now { get; set; } = now; public override DateTimeOffset GetUtcNow() => new(Now); }
    private sealed class NoNetworkFx : ILiveFxRateService
    {
        public Task<T> UseFreshRateAsync<T>(string source, string destination, FxRateUse use, Func<ExchangeRate, Guid, CancellationToken, Task<T>> consume, CancellationToken ct = default)
            => throw new InvalidOperationException("Only the real identity USD-to-USD rate is allowed in this fixture.");
    }
}
