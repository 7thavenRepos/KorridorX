using KorridorX.Data;
using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using KorridorX.Models.Enums;
using KorridorX.Models.Providers;
using KorridorX.Services.Compliance;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace KorridorX.Tests;

public sealed class ComplianceGateIdentityMappingTests
{
    [Fact]
    public async Task Verified_embedded_child_mapping_does_not_verify_parent_company()
    {
        await using var db = Context(); var business = await BusinessAsync(db);
        db.ProviderCustomers.Add(new() { BusinessProfileId = business.Id, BusinessCustomerId = Guid.NewGuid(), ProviderCustomerId = "child", ProviderStatus = "VERIFIED" });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ComplianceGateService(db).EnsureBusinessCanInitiateMoneyMovementAsync(business.Id, ProviderCode.Blaaiz));
    }

    [Fact]
    public async Task Parent_identity_is_selected_independently_of_child_order()
    {
        await using var db = Context(); var business = await BusinessAsync(db);
        db.ProviderCustomers.AddRange(
            new ProviderCustomer { BusinessProfileId = business.Id, BusinessCustomerId = Guid.NewGuid(), ProviderCustomerId = "child", ProviderStatus = "VERIFIED" },
            new ProviderCustomer { BusinessProfileId = business.Id, ProviderCustomerId = "parent", ProviderStatus = "VERIFIED" });
        await db.SaveChangesAsync();
        var result = await new ComplianceGateService(db).EnsureBusinessCanInitiateMoneyMovementAsync(business.Id, ProviderCode.Blaaiz);
        Assert.Equal("parent", result.ProviderCustomerId);
    }

    [Fact]
    public async Task Duplicate_independent_parent_mappings_fail_closed()
    {
        await using var db = Context(); var business = await BusinessAsync(db);
        db.ProviderCustomers.AddRange(
            new ProviderCustomer { BusinessProfileId = business.Id, ProviderCustomerId = "one", ProviderStatus = "VERIFIED" },
            new ProviderCustomer { BusinessProfileId = business.Id, ProviderCustomerId = "two", ProviderStatus = "VERIFIED" });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ComplianceGateService(db).EnsureBusinessCanInitiateMoneyMovementAsync(business.Id, ProviderCode.Blaaiz));
    }

    [Theory]
    [InlineData("", "VERIFIED")]
    [InlineData("   ", "VERIFIED")]
    [InlineData("parent", "PENDING")]
    [InlineData("parent", "PROCESSING")]
    [InlineData("parent", null)]
    public async Task Nonblank_verified_parent_identity_is_required(string providerId, string? status)
    {
        await using var db = Context(); var business = await BusinessAsync(db);
        db.ProviderCustomers.Add(new() { BusinessProfileId = business.Id, ProviderCustomerId = providerId, ProviderStatus = status });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ComplianceGateService(db).EnsureBusinessCanInitiateMoneyMovementAsync(business.Id, ProviderCode.Blaaiz));
    }

    [Fact]
    public async Task A_mixed_person_company_mapping_cannot_supply_individual_identity()
    {
        await using var db = Context();
        var profile = new CustomerProfile { UserId = Guid.NewGuid(), KycStatus = KycStatus.Approved };
        db.CustomerProfiles.Add(profile);
        db.KycProfiles.Add(new() { CustomerProfileId = profile.Id, Status = KycStatus.Approved });
        db.ProviderCustomers.Add(new() { CustomerProfileId = profile.Id, BusinessProfileId = Guid.NewGuid(),
            ProviderCustomerId = "mixed", ProviderStatus = "VERIFIED" });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ComplianceGateService(db).EnsureCanInitiateMoneyMovementAsync(profile.Id, ProviderCode.Blaaiz));
    }

    private static AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
    private static async Task<BusinessProfile> BusinessAsync(AppDbContext db)
    {
        var business = new BusinessProfile { OwnerUserId = Guid.NewGuid(), BusinessName = "Mapping fixture", KybStatus = KybStatus.Approved };
        db.BusinessProfiles.Add(business);
        db.BusinessKybApplications.Add(new() { BusinessProfileId = business.Id, Status = KybStatus.Approved });
        await db.SaveChangesAsync();
        return business;
    }
}
