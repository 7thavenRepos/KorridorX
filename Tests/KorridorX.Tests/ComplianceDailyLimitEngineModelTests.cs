using System.Data;
using KorridorX.Configuration;
using KorridorX.Data;
using KorridorX.Models.Compliance;
using KorridorX.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace KorridorX.Tests;

// No host/database/provider is started; these inspect the production EF model.
public sealed class ComplianceDailyLimitEngineModelTests
{
    private static AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql("Host=127.0.0.1;Database=korridorx_model_only;Username=model_only").Options);
    private static IEntityType Assignment(AppDbContext context) =>
        context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(ComplianceDailyLimitSubjectAssignment))!;

    [Fact]
    public void Foundation_does_not_assign_or_enable_existing_customers()
    {
        var assignment = new ComplianceDailyLimitSubjectAssignment();
        Assert.False(assignment.IsActive);
        Assert.Null(assignment.AssignedByUserId);
        Assert.Null(assignment.AssignedAtUtc);
        Assert.Null(assignment.EvidenceReference);
        Assert.Null(assignment.AssignmentReason);
        Assert.Equal(1L, assignment.Revision);
        Assert.False(new ComplianceDailyLimitOptions().IsEnabled);
        Assert.Equal(60, new ComplianceDailyLimitOptions().MaxFxAgeSeconds);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(60, true)]
    [InlineData(300, true)]
    [InlineData(301, false)]
    public void Valuation_freshness_has_a_bounded_short_configuration(int seconds, bool valid) =>
        Assert.Equal(valid, new ComplianceDailyLimitOptionsValidator().Validate(null,
            new ComplianceDailyLimitOptions { MaxFxAgeSeconds = seconds }).Succeeded);

    [Fact]
    public void Assignment_identity_cannot_be_reset_by_soft_deletion_or_tenant_change()
    {
        using var context = Context();
        var entity = Assignment(context);
        var index = Assert.Single(entity.GetIndexes(), x => x.GetDatabaseName() == "UX_DailyLimitAssignments_Subject");
        Assert.True(index.IsUnique);
        Assert.Null(index.GetFilter());
        Assert.Equal(new[] { "SubjectType", "SubjectId" }, index.Properties.Select(x => x.Name));
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    [Theory]
    [InlineData("SubjectType")]
    [InlineData("SubjectId")]
    [InlineData("TenantBusinessProfileId")]
    public void Persisted_assignment_subject_cannot_be_rebound(string field)
    {
        using var context = Context();
        Assert.Equal(PropertySaveBehavior.Throw, Assignment(context).FindProperty(field)!.GetAfterSaveBehavior());
    }

    [Theory]
    [InlineData("TenantBusinessProfileId")]
    [InlineData("JurisdictionId")]
    public void Assignment_references_retain_tenant_and_jurisdiction_history(string field)
    {
        using var context = Context();
        var foreignKey = Assert.Single(Assignment(context).GetForeignKeys(), x => x.Properties.Single().Name == field);
        Assert.Equal(DeleteBehavior.Restrict, foreignKey.DeleteBehavior);
    }

    [Theory]
    [InlineData("CK_DailyLimitAssignments_SubjectId")]
    [InlineData("CK_DailyLimitAssignments_Subject")]
    [InlineData("CK_DailyLimitAssignments_Review")]
    public void Assignment_requires_explicit_review_and_valid_financial_subject_shape(string constraint)
    {
        using var context = Context();
        Assert.Contains(Assignment(context).GetCheckConstraints(), x => x.Name == constraint);
    }

    [Theory]
    [InlineData("AssignmentReason", 1000)]
    [InlineData("EvidenceReference", 200)]
    public void Assignment_review_evidence_is_bounded(string field, int bound)
    {
        using var context = Context();
        Assert.Equal(bound, Assignment(context).FindProperty(field)!.GetMaxLength());
    }

    [Fact]
    public void Assignment_revision_is_explicit_concurrency_and_activation_defaults_off()
    {
        using var context = Context();
        var entity = Assignment(context);
        Assert.True(entity.FindProperty("Revision")!.IsConcurrencyToken);
        Assert.Equal(1L, entity.FindProperty("Revision")!.GetDefaultValue());
        Assert.Equal(false, entity.FindProperty("IsActive")!.GetDefaultValue());
    }

    [Theory]
    [InlineData("UsageId")]
    [InlineData("PolicyVersionId")]
    [InlineData("OperationType")]
    [InlineData("OperationId")]
    [InlineData("AttemptNumber")]
    [InlineData("SourceCurrencyCode")]
    [InlineData("SourcePrincipal")]
    [InlineData("ReferenceCurrencyCode")]
    [InlineData("ReferenceAmount")]
    [InlineData("FxRate")]
    [InlineData("FxRateObservationId")]
    [InlineData("FxObservedAtUtc")]
    [InlineData("FxRateSource")]
    [InlineData("AcceptedAtUtc")]
    public void Accepted_operation_identity_and_valuation_cannot_be_rewritten(string field)
    {
        using var context = Context();
        var entity = context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(ComplianceDailyLimitReservation))!;
        Assert.Equal(PropertySaveBehavior.Throw, entity.FindProperty(field)!.GetAfterSaveBehavior());
    }

    [Theory]
    [InlineData("SubjectType")]
    [InlineData("SubjectId")]
    [InlineData("TenantBusinessProfileId")]
    [InlineData("CustomerType")]
    [InlineData("UsageDate")]
    [InlineData("WindowStartUtc")]
    [InlineData("WindowEndUtc")]
    [InlineData("JurisdictionId")]
    [InlineData("TimeZoneId")]
    [InlineData("ReferenceCurrencyCode")]
    [InlineData("OpeningPolicyVersionId")]
    public void Opening_day_identity_cannot_be_rebound_or_revalued(string field)
    {
        using var context = Context();
        var entity = context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(ComplianceDailyLimitUsage))!;
        Assert.Equal(PropertySaveBehavior.Throw, entity.FindProperty(field)!.GetAfterSaveBehavior());
    }

    [Fact]
    public void Late_success_retains_release_history_without_weakening_active_operation_uniqueness()
    {
        using var context = Context();
        var entity = context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(ComplianceDailyLimitReservation))!;
        var constraint = Assert.Single(entity.GetCheckConstraints(), x => x.Name == "CK_DailyLimitReservations_LateConsumption");
        Assert.Contains("\"Status\" = 3", constraint.Sql);
        Assert.Contains("\"LateConsumedAtUtc\" >= \"ReleasedAtUtc\"", constraint.Sql);
        var resolution = Assert.Single(entity.GetCheckConstraints(), x => x.Name == "CK_DailyLimitReservations_ReviewResolution");
        Assert.Contains("\"RequiresOperationalReview\"", resolution.Sql);
        Assert.Contains("\"OperationalReviewResolvedAtUtc\" >= \"LateConsumedAtUtc\"", resolution.Sql);
        Assert.Equal(500, entity.FindProperty("OperationalReviewResolutionReason")!.GetMaxLength());
        Assert.True(entity.FindProperty("LateConsumedAtUtc")!.IsNullable);
        Assert.Equal(false, entity.FindProperty("RequiresOperationalReview")!.GetDefaultValue());
        var index = Assert.Single(entity.GetIndexes(), x => x.GetDatabaseName() == "UX_DailyLimitReservations_AcceptedOperation");
        Assert.Equal("\"Status\" IN (1, 2)", index.GetFilter());
        Assert.True(index.IsUnique);
        var reviewIndex = Assert.Single(entity.GetIndexes(), x => x.GetDatabaseName() == "IX_DailyLimitReservations_OperationalReview");
        Assert.Equal("\"RequiresOperationalReview\" = TRUE", reviewIndex.GetFilter());
        Assert.DoesNotContain("IsDeleted", reviewIndex.GetFilter()!);
        var reservation = new ComplianceDailyLimitReservation();
        Assert.Null(reservation.LateConsumedAtUtc);
        Assert.False(reservation.RequiresOperationalReview);
        Assert.Null(reservation.OperationalReviewResolvedAtUtc);
        Assert.Null(reservation.OperationalReviewResolvedByUserId);
        Assert.Null(reservation.OperationalReviewResolutionReason);
        Assert.Equal(ComplianceDailyLimitReservationStatus.Reserved, reservation.Status);
    }
}
