using System.Data;
using KorridorX.Data;
using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using KorridorX.Models.Enums;
using KorridorX.Models.Fx;
using KorridorX.Models.Lookups;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace KorridorX.Tests;

// Metadata-only tests: no application host, fixture, connection open or migration.
public sealed class ComplianceDailyLimitModelTests
{
    private static AppDbContext CreateContext() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql("Host=127.0.0.1;Database=korridorx_model_only;Username=model_only")
        .Options);

    private static IEntityType Entity<T>(AppDbContext context) =>
        context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(T))!;

    [Fact]
    public void Foundation_defaults_cannot_activate_a_new_limit_policy()
    {
        Assert.False(new ComplianceJurisdiction().IsActive);
        Assert.Equal(ComplianceDailyLimitPolicyStatus.Draft, new ComplianceDailyLimitPolicyVersion().Status);
        Assert.Null(new ComplianceDailyLimitPolicyVersion().PublishedAtUtc);

        using var context = CreateContext();
        Assert.False((bool)Entity<ComplianceJurisdiction>(context)
            .FindProperty(nameof(ComplianceJurisdiction.IsActive))!.GetDefaultValue()!);
        Assert.Equal(ComplianceDailyLimitPolicyStatus.Draft, Entity<ComplianceDailyLimitPolicyVersion>(context)
            .FindProperty(nameof(ComplianceDailyLimitPolicyVersion.Status))!.GetDefaultValue());
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    [Fact]
    public void Usage_has_one_unfiltered_subject_day_key_across_policy_changes()
    {
        using var context = CreateContext();
        var usage = Entity<ComplianceDailyLimitUsage>(context);
        var key = Assert.Single(usage.GetIndexes(), x => x.IsUnique);
        Assert.Equal(new[] { "SubjectType", "SubjectId", "UsageDate" }, key.Properties.Select(x => x.Name));
        Assert.Null(key.GetFilter());
        Assert.Equal("date", usage.FindProperty(nameof(ComplianceDailyLimitUsage.UsageDate))!.GetColumnType());
    }

    [Fact]
    public void Reservation_attempt_and_live_operation_uniqueness_survive_soft_deletion()
    {
        using var context = CreateContext();
        var indexes = Entity<ComplianceDailyLimitReservation>(context).GetIndexes().Where(x => x.IsUnique).ToArray();
        var attempt = Assert.Single(indexes, x => x.Properties.Count == 3);
        Assert.Equal(new[] { "OperationType", "OperationId", "AttemptNumber" }, attempt.Properties.Select(x => x.Name));
        Assert.Null(attempt.GetFilter());
        var accepted = Assert.Single(indexes, x => x.Properties.Count == 2);
        Assert.Equal(new[] { "OperationType", "OperationId" }, accepted.Properties.Select(x => x.Name));
        Assert.Equal("\"Status\" IN (1, 2)", accepted.GetFilter());
        Assert.DoesNotContain("IsDeleted", accepted.GetFilter()!);
    }

    [Fact]
    public void Published_policy_versions_have_unique_lineage_and_start_dates()
    {
        using var context = CreateContext();
        var indexes = Entity<ComplianceDailyLimitPolicyVersion>(context).GetIndexes().Where(x => x.IsUnique).ToArray();
        var version = Assert.Single(indexes, x => x.Properties.Last().Name == "Version");
        Assert.Equal(new[] { "JurisdictionId", "CustomerType", "Version" }, version.Properties.Select(x => x.Name));
        Assert.Null(version.GetFilter());
        var start = Assert.Single(indexes, x => x.Properties.Last().Name == "EffectiveFromUtc");
        Assert.Equal("\"PublishedAtUtc\" IS NOT NULL", start.GetFilter());
    }

    [Theory]
    [InlineData(typeof(ComplianceJurisdiction))]
    [InlineData(typeof(ComplianceDailyLimitPolicyVersion))]
    [InlineData(typeof(ComplianceDailyLimitUsage))]
    [InlineData(typeof(ComplianceDailyLimitReservation))]
    public void Foundation_rows_have_explicit_revision_concurrency(Type type)
    {
        using var context = CreateContext();
        var entity = context.GetService<IDesignTimeModel>().Model.FindEntityType(type)!;
        var revision = entity.FindProperty("Revision")!;
        Assert.Equal(typeof(long), revision.ClrType);
        Assert.True(revision.IsConcurrencyToken);
        Assert.Equal(1L, revision.GetDefaultValue());
    }

    [Fact]
    public void Frozen_amounts_keep_existing_financial_precision()
    {
        using var context = CreateContext();
        var properties = new[]
        {
            Entity<ComplianceDailyLimitPolicyVersion>(context).FindProperty("DailyLimit"),
            Entity<ComplianceDailyLimitUsage>(context).FindProperty("ReservedAmount"),
            Entity<ComplianceDailyLimitUsage>(context).FindProperty("ConsumedAmount"),
            Entity<ComplianceDailyLimitReservation>(context).FindProperty("SourcePrincipal"),
            Entity<ComplianceDailyLimitReservation>(context).FindProperty("ReferenceAmount"),
            Entity<ComplianceDailyLimitReservation>(context).FindProperty("FxRate")
        };
        Assert.All(properties, property =>
        {
            Assert.Equal(36, property!.GetPrecision());
            Assert.Equal(18, property.GetScale());
        });
    }

    [Fact]
    public void Policy_usage_and_valuation_evidence_cannot_cascade_delete_history()
    {
        using var context = CreateContext();
        var entities = new[]
        {
            Entity<ComplianceJurisdiction>(context), Entity<ComplianceDailyLimitPolicyVersion>(context),
            Entity<ComplianceDailyLimitUsage>(context), Entity<ComplianceDailyLimitReservation>(context)
        };
        Assert.All(entities.SelectMany(x => x.GetForeignKeys()), fk => Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior));
        Assert.Contains(Entity<ComplianceDailyLimitUsage>(context).GetForeignKeys(),
            fk => fk.PrincipalEntityType.ClrType == typeof(BusinessProfile) && fk.Properties.Single().Name == "TenantBusinessProfileId");
        Assert.Contains(Entity<ComplianceDailyLimitReservation>(context).GetForeignKeys(),
            fk => fk.PrincipalEntityType.ClrType == typeof(FxRateObservation) && fk.Properties.Single().Name == "FxRateObservationId");
        Assert.Contains(Entity<ComplianceJurisdiction>(context).GetForeignKeys(),
            fk => fk.PrincipalEntityType.ClrType == typeof(Country));
        Assert.Contains(Entity<ComplianceDailyLimitPolicyVersion>(context).GetForeignKeys(),
            fk => fk.PrincipalEntityType.ClrType == typeof(Asset));
        // The polymorphic subject still requires a service-side identity/tenant
        // lookup in M06; no metadata test claims it proves actual ownership.
        Assert.DoesNotContain(Entity<ComplianceDailyLimitUsage>(context).GetForeignKeys(),
            fk => fk.Properties.Any(x => x.Name == "SubjectId"));
    }

    [Fact]
    public void Database_model_includes_required_budget_and_lifecycle_guards()
    {
        using var context = CreateContext();
        var usage = Entity<ComplianceDailyLimitUsage>(context).GetCheckConstraints().Select(x => x.Name).ToArray();
        Assert.Contains("CK_DailyLimitUsages_Subject", usage);
        Assert.Contains("CK_DailyLimitUsages_Window", usage);
        Assert.Contains("CK_DailyLimitUsages_Amounts", usage);
        var reservation = Entity<ComplianceDailyLimitReservation>(context).GetCheckConstraints().Select(x => x.Name).ToArray();
        Assert.Contains("CK_DailyLimitReservations_Valuation", reservation);
        Assert.Contains("CK_DailyLimitReservations_State", reservation);
        Assert.Contains("CK_DailyLimitReservations_Amounts", reservation);
        Assert.Contains("CK_DailyLimitReservations_Operation", reservation);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }
}
