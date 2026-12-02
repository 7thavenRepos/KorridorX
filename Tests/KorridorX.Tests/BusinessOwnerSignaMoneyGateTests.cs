using KorridorX.Data;
using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using KorridorX.Models.Enums;
using KorridorX.Models.Providers;
using KorridorX.Services.Compliance;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Tests;

public sealed class BusinessOwnerSignaMoneyGateTests
{
    [Theory]
    [InlineData(ComplianceCaseStatus.Open, null, true)]
    [InlineData(ComplianceCaseStatus.InReview, null, true)]
    [InlineData(ComplianceCaseStatus.Resolved, ComplianceCaseDecision.ConfirmedMatch, true)]
    [InlineData(ComplianceCaseStatus.Resolved, ComplianceCaseDecision.ReportFiled, true)]
    [InlineData(ComplianceCaseStatus.Resolved, ComplianceCaseDecision.FalsePositive, false)]
    [InlineData(ComplianceCaseStatus.Closed, ComplianceCaseDecision.ConfirmedMatch, false)]
    public async Task ApprovedCompany_IsHeldByItsOwnerCaseWithoutChangingKyb(
        ComplianceCaseStatus status, ComplianceCaseDecision? decision, bool blocked)
    {
        await using var db = CreateDb();
        var company = await SeedCompany(db);
        db.ComplianceCases.Add(new ComplianceCase
        {
            BusinessProfileId = company.Id, BusinessBeneficialOwnerId = Guid.NewGuid(),
            Status = status, Decision = decision, IsBlocking = true
        });
        await db.SaveChangesAsync();
        var service = new ComplianceGateService(db);
        if (blocked)
            await Assert.ThrowsAsync<InvalidOperationException>(() => service
                .EnsureBusinessCanInitiateMoneyMovementAsync(company.Id, ProviderCode.Blaaiz));
        else
            Assert.Equal("company-customer", (await service
                .EnsureBusinessCanInitiateMoneyMovementAsync(company.Id, ProviderCode.Blaaiz)).ProviderCustomerId);
        Assert.Equal(KybStatus.Approved, company.KybStatus);
        Assert.Equal(KybStatus.Approved, (await db.BusinessKybApplications.SingleAsync()).Status);
        Assert.Equal("VERIFIED", (await db.ProviderCustomers.SingleAsync()).ProviderStatus);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DeletedOrOtherCompanyCase_DoesNotHoldThisCompany(bool deleted, bool otherCompany)
    {
        await using var db = CreateDb();
        var company = await SeedCompany(db);
        db.ComplianceCases.Add(new ComplianceCase
        {
            BusinessProfileId = otherCompany ? Guid.NewGuid() : company.Id,
            IsDeleted = deleted, IsBlocking = true, Status = ComplianceCaseStatus.Open
        });
        await db.SaveChangesAsync();
        Assert.Equal("company-customer", (await new ComplianceGateService(db)
            .EnsureBusinessCanInitiateMoneyMovementAsync(company.Id, ProviderCode.Blaaiz)).ProviderCustomerId);
    }

    [Theory]
    [InlineData(KybStatus.Pending, "VERIFIED")]
    [InlineData(KybStatus.Approved, "PENDING")]
    public async Task ClearCases_DoNotReplaceCompanyOrProviderApproval(KybStatus companyStatus, string providerStatus)
    {
        await using var db = CreateDb();
        var company = await SeedCompany(db);
        company.KybStatus = companyStatus;
        (await db.ProviderCustomers.SingleAsync()).ProviderStatus = providerStatus;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ComplianceGateService(db)
            .EnsureBusinessCanInitiateMoneyMovementAsync(company.Id, ProviderCode.Blaaiz));
    }

    private static AppDbContext CreateDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase("owner-money-gate-" + Guid.NewGuid()).Options);

    private static async Task<BusinessProfile> SeedCompany(AppDbContext db)
    {
        var company = new BusinessProfile { BusinessName = "Fixture", KybStatus = KybStatus.Approved };
        db.BusinessProfiles.Add(company);
        db.BusinessKybApplications.Add(new BusinessKybApplication
        { BusinessProfileId = company.Id, Status = KybStatus.Approved });
        db.ProviderCustomers.Add(new ProviderCustomer
        { BusinessProfileId = company.Id, ProviderCode = ProviderCode.Blaaiz,
          ProviderCustomerId = "company-customer", ProviderStatus = "VERIFIED" });
        await db.SaveChangesAsync();
        return company;
    }
}
