using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using KorridorX.Models.Enums;
using KorridorX.Models.Fx;
using KorridorX.Models.Lookups;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace KorridorX.Data.Configurations;

public sealed class ComplianceJurisdictionConfiguration : IEntityTypeConfiguration<ComplianceJurisdiction>
{
    public void Configure(EntityTypeBuilder<ComplianceJurisdiction> b)
    {
        b.ToTable("ComplianceJurisdictions", t =>
        {
            t.HasCheckConstraint("CK_ComplianceJurisdictions_Code", "length(trim(\"Code\")) > 0 AND length(trim(\"Name\")) > 0");
            t.HasCheckConstraint("CK_ComplianceJurisdictions_Zone", "length(trim(\"TimeZoneId\")) > 0");
            t.HasCheckConstraint("CK_ComplianceJurisdictions_Revision", "\"Revision\" >= 1");
        });
        // Jurisdiction codes remain unique even after soft deletion.
        b.HasIndex(x => x.Code).IsUnique();
        b.HasIndex(x => new { x.CountryCode, x.IsActive });
        b.HasOne<Country>().WithMany().HasForeignKey(x => x.CountryCode).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Code).HasMaxLength(50).IsRequired();
        b.Property(x => x.Name).HasMaxLength(150).IsRequired();
        b.Property(x => x.CountryCode).HasMaxLength(10).IsRequired();
        b.Property(x => x.TimeZoneId).HasMaxLength(100).IsRequired();
        b.Property(x => x.IsActive).HasDefaultValue(false);
        b.Property(x => x.Revision).HasDefaultValue(1L).IsConcurrencyToken();
    }
}

public sealed class ComplianceDailyLimitPolicyVersionConfiguration : IEntityTypeConfiguration<ComplianceDailyLimitPolicyVersion>
{
    public void Configure(EntityTypeBuilder<ComplianceDailyLimitPolicyVersion> b)
    {
        b.ToTable("ComplianceDailyLimitPolicyVersions", t =>
        {
            t.HasCheckConstraint("CK_DailyLimitPolicyVersions_Amounts", "\"DailyLimit\" >= 0 AND \"Version\" >= 1 AND \"Revision\" >= 1");
            t.HasCheckConstraint("CK_DailyLimitPolicyVersions_Type", "\"CustomerType\" IN (1, 2)");
            t.HasCheckConstraint("CK_DailyLimitPolicyVersions_State", "(\"Status\" = 1 AND \"PublishedAtUtc\" IS NULL AND \"PublishedByUserId\" IS NULL) OR (\"Status\" IN (2, 3) AND \"PublishedAtUtc\" IS NOT NULL AND \"PublishedByUserId\" IS NOT NULL)");
            t.HasCheckConstraint("CK_DailyLimitPolicyVersions_Zone", "length(trim(\"TimeZoneId\")) > 0");
        });
        b.HasIndex(x => new { x.JurisdictionId, x.CustomerType, x.Version }).IsUnique()
            .HasDatabaseName("UX_DailyLimitPolicyVersions_LineageVersion");
        // Retired versions retain the original publication/effective-date history.
        b.HasIndex(x => new { x.JurisdictionId, x.CustomerType, x.EffectiveFromUtc }).IsUnique()
            .HasFilter("\"PublishedAtUtc\" IS NOT NULL")
            .HasDatabaseName("UX_DailyLimitPolicyVersions_PublishedStart");
        b.HasIndex(x => new { x.JurisdictionId, x.CustomerType, x.Status, x.EffectiveFromUtc })
            .HasDatabaseName("IX_DailyLimitPolicyVersions_Resolution");
        b.HasOne<ComplianceJurisdiction>().WithMany().HasForeignKey(x => x.JurisdictionId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Asset>().WithMany().HasForeignKey(x => x.ReferenceCurrencyCode).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.ReferenceCurrencyCode).HasMaxLength(20).IsRequired();
        b.Property(x => x.TimeZoneId).HasMaxLength(100).IsRequired();
        b.Property(x => x.DailyLimit).HasPrecision(36, 18);
        b.Property(x => x.Version).HasDefaultValue(1);
        b.Property(x => x.Status).HasDefaultValue(ComplianceDailyLimitPolicyStatus.Draft);
        b.Property(x => x.Revision).HasDefaultValue(1L).IsConcurrencyToken();
    }
}

public sealed class ComplianceDailyLimitUsageConfiguration : IEntityTypeConfiguration<ComplianceDailyLimitUsage>
{
    public void Configure(EntityTypeBuilder<ComplianceDailyLimitUsage> b)
    {
        b.ToTable("ComplianceDailyLimitUsages", t =>
        {
            t.HasCheckConstraint("CK_DailyLimitUsages_Amounts", "\"ReservedAmount\" >= 0 AND \"ConsumedAmount\" >= 0 AND \"Revision\" >= 1");
            t.HasCheckConstraint("CK_DailyLimitUsages_Window", "\"WindowEndUtc\" > \"WindowStartUtc\"");
            t.HasCheckConstraint("CK_DailyLimitUsages_SubjectId", "\"SubjectId\" <> '00000000-0000-0000-0000-000000000000'::uuid");
            t.HasCheckConstraint("CK_DailyLimitUsages_Subject", "(\"SubjectType\" = 1 AND \"TenantBusinessProfileId\" IS NULL AND \"CustomerType\" = 1) OR (\"SubjectType\" = 2 AND \"TenantBusinessProfileId\" IS NOT NULL AND \"TenantBusinessProfileId\" = \"SubjectId\" AND \"CustomerType\" = 2) OR (\"SubjectType\" = 3 AND \"TenantBusinessProfileId\" IS NOT NULL AND \"CustomerType\" IN (1, 2))");
            t.HasCheckConstraint("CK_DailyLimitUsages_Zone", "length(trim(\"TimeZoneId\")) > 0");
        });
        // Policy, currency, tenant or jurisdiction changes must not mint a second
        // bucket for the same subject and calendar date. No soft-delete filter.
        b.HasIndex(x => new { x.SubjectType, x.SubjectId, x.UsageDate }).IsUnique()
            .HasDatabaseName("UX_DailyLimitUsages_SubjectDate");
        b.HasIndex(x => new { x.TenantBusinessProfileId, x.UsageDate })
            .HasDatabaseName("IX_DailyLimitUsages_TenantDate");
        b.HasOne<BusinessProfile>().WithMany().HasForeignKey(x => x.TenantBusinessProfileId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ComplianceJurisdiction>().WithMany().HasForeignKey(x => x.JurisdictionId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ComplianceDailyLimitPolicyVersion>().WithMany().HasForeignKey(x => x.OpeningPolicyVersionId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Asset>().WithMany().HasForeignKey(x => x.ReferenceCurrencyCode).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.UsageDate).HasColumnType("date");
        b.Property(x => x.TimeZoneId).HasMaxLength(100).IsRequired();
        b.Property(x => x.ReferenceCurrencyCode).HasMaxLength(20).IsRequired();
        b.Property(x => x.ReservedAmount).HasPrecision(36, 18);
        b.Property(x => x.ConsumedAmount).HasPrecision(36, 18);
        b.Property(x => x.Revision).HasDefaultValue(1L).IsConcurrencyToken();
        foreach (var name in new[]
        {
            nameof(ComplianceDailyLimitUsage.SubjectType), nameof(ComplianceDailyLimitUsage.SubjectId),
            nameof(ComplianceDailyLimitUsage.TenantBusinessProfileId), nameof(ComplianceDailyLimitUsage.CustomerType),
            nameof(ComplianceDailyLimitUsage.UsageDate), nameof(ComplianceDailyLimitUsage.WindowStartUtc),
            nameof(ComplianceDailyLimitUsage.WindowEndUtc), nameof(ComplianceDailyLimitUsage.JurisdictionId),
            nameof(ComplianceDailyLimitUsage.TimeZoneId), nameof(ComplianceDailyLimitUsage.ReferenceCurrencyCode),
            nameof(ComplianceDailyLimitUsage.OpeningPolicyVersionId)
        })
            b.Property(name).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
    }
}

public sealed class ComplianceDailyLimitReservationConfiguration : IEntityTypeConfiguration<ComplianceDailyLimitReservation>
{
    public void Configure(EntityTypeBuilder<ComplianceDailyLimitReservation> b)
    {
        b.ToTable("ComplianceDailyLimitReservations", t =>
        {
            t.HasCheckConstraint("CK_DailyLimitReservations_Exclusion", "(\"ExclusionId\" IS NULL AND \"ExclusionRevision\" IS NULL) OR (\"ExclusionId\" IS NOT NULL AND \"ExclusionRevision\" IS NOT NULL AND \"ExclusionRevision\" >= 1)");
            t.HasCheckConstraint("CK_DailyLimitReservations_Amounts", "\"SourcePrincipal\" > 0 AND \"ReferenceAmount\" > 0 AND \"FxRate\" > 0 AND \"AttemptNumber\" >= 1 AND \"Revision\" >= 1");
            t.HasCheckConstraint("CK_DailyLimitReservations_Operation", "\"OperationType\" IN (1, 2, 3, 4) AND \"OperationId\" <> '00000000-0000-0000-0000-000000000000'::uuid");
            t.HasCheckConstraint("CK_DailyLimitReservations_Valuation", "(\"SourceCurrencyCode\" = \"ReferenceCurrencyCode\" AND \"FxRate\" = 1 AND \"ReferenceAmount\" = \"SourcePrincipal\" AND \"FxRateObservationId\" IS NULL AND \"FxObservedAtUtc\" IS NULL) OR (\"SourceCurrencyCode\" <> \"ReferenceCurrencyCode\" AND \"FxRateObservationId\" IS NOT NULL AND \"FxObservedAtUtc\" IS NOT NULL AND \"FxObservedAtUtc\" <= \"AcceptedAtUtc\")");
            t.HasCheckConstraint("CK_DailyLimitReservations_RateSource", "length(trim(\"FxRateSource\")) > 0");
            t.HasCheckConstraint("CK_DailyLimitReservations_LateConsumption", "\"LateConsumedAtUtc\" IS NULL OR (\"Status\" = 3 AND \"ReleasedAtUtc\" IS NOT NULL AND \"LateConsumedAtUtc\" >= \"ReleasedAtUtc\")");
            t.HasCheckConstraint("CK_DailyLimitReservations_ReviewResolution", "(\"OperationalReviewResolvedAtUtc\" IS NULL AND \"OperationalReviewResolvedByUserId\" IS NULL AND \"OperationalReviewResolutionReason\" IS NULL AND (\"LateConsumedAtUtc\" IS NULL OR \"RequiresOperationalReview\")) OR (NOT \"RequiresOperationalReview\" AND \"LateConsumedAtUtc\" IS NOT NULL AND \"OperationalReviewResolvedAtUtc\" IS NOT NULL AND \"OperationalReviewResolvedAtUtc\" >= \"LateConsumedAtUtc\" AND \"OperationalReviewResolvedByUserId\" IS NOT NULL AND \"OperationalReviewResolvedByUserId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"OperationalReviewResolutionReason\" IS NOT NULL AND length(trim(\"OperationalReviewResolutionReason\")) > 0)");
            t.HasCheckConstraint("CK_DailyLimitReservations_State", "(\"Status\" = 1 AND \"ConsumedAtUtc\" IS NULL AND \"ReleasedAtUtc\" IS NULL AND \"ReleaseReason\" IS NULL) OR (\"Status\" = 2 AND \"ConsumedAtUtc\" IS NOT NULL AND \"ConsumedAtUtc\" >= \"AcceptedAtUtc\" AND \"ReleasedAtUtc\" IS NULL AND \"ReleaseReason\" IS NULL) OR (\"Status\" = 3 AND \"ReleasedAtUtc\" IS NOT NULL AND \"ReleasedAtUtc\" >= \"AcceptedAtUtc\" AND \"ConsumedAtUtc\" IS NULL AND \"ReleaseReason\" IS NOT NULL AND length(trim(\"ReleaseReason\")) > 0)");
        });
        b.HasIndex(x => new { x.OperationType, x.OperationId, x.AttemptNumber }).IsUnique()
            .HasDatabaseName("UX_DailyLimitReservations_OperationAttempt");
        // Reserved and consumed operations cannot be accepted a second time.
        // Releasing an attempt permits an explicitly revalidated later attempt.
        b.HasIndex(x => new { x.OperationType, x.OperationId }).IsUnique()
            .HasFilter("\"Status\" IN (1, 2)")
            .HasDatabaseName("UX_DailyLimitReservations_AcceptedOperation");
        b.HasIndex(x => new { x.UsageId, x.Status })
            .HasDatabaseName("IX_DailyLimitReservations_UsageStatus");
        b.HasIndex(x => x.UsageId)
            .HasFilter("\"RequiresOperationalReview\" = TRUE")
            .HasDatabaseName("IX_DailyLimitReservations_OperationalReview");
        b.HasOne<ComplianceDailyLimitUsage>().WithMany().HasForeignKey(x => x.UsageId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ComplianceDailyLimitExclusion>().WithMany().HasForeignKey(x => x.ExclusionId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.ExclusionId).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
        b.Property(x => x.ExclusionRevision).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
        b.HasOne<ComplianceDailyLimitPolicyVersion>().WithMany().HasForeignKey(x => x.PolicyVersionId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<FxRateObservation>().WithMany().HasForeignKey(x => x.FxRateObservationId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Asset>().WithMany().HasForeignKey(x => x.SourceCurrencyCode).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Asset>().WithMany().HasForeignKey(x => x.ReferenceCurrencyCode).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.SourceCurrencyCode).HasMaxLength(20).IsRequired();
        b.Property(x => x.ReferenceCurrencyCode).HasMaxLength(20).IsRequired();
        b.Property(x => x.FxRateSource).HasMaxLength(100).IsRequired();
        b.Property(x => x.ReleaseReason).HasMaxLength(1000);
        b.Property(x => x.SourcePrincipal).HasPrecision(36, 18);
        b.Property(x => x.ReferenceAmount).HasPrecision(36, 18);
        b.Property(x => x.FxRate).HasPrecision(36, 18);
        b.Property(x => x.AttemptNumber).HasDefaultValue(1);
        b.Property(x => x.Status).HasDefaultValue(ComplianceDailyLimitReservationStatus.Reserved);
        b.Property(x => x.RequiresOperationalReview).HasDefaultValue(false);
        b.Property(x => x.OperationalReviewResolutionReason).HasMaxLength(500);
        b.Property(x => x.Revision).HasDefaultValue(1L).IsConcurrencyToken();
        foreach (var name in new[]
        {
            nameof(ComplianceDailyLimitReservation.UsageId), nameof(ComplianceDailyLimitReservation.PolicyVersionId),
            nameof(ComplianceDailyLimitReservation.OperationType), nameof(ComplianceDailyLimitReservation.OperationId),
            nameof(ComplianceDailyLimitReservation.AttemptNumber), nameof(ComplianceDailyLimitReservation.SourceCurrencyCode),
            nameof(ComplianceDailyLimitReservation.SourcePrincipal), nameof(ComplianceDailyLimitReservation.ReferenceCurrencyCode),
            nameof(ComplianceDailyLimitReservation.ReferenceAmount), nameof(ComplianceDailyLimitReservation.FxRate),
            nameof(ComplianceDailyLimitReservation.FxRateObservationId), nameof(ComplianceDailyLimitReservation.FxObservedAtUtc),
            nameof(ComplianceDailyLimitReservation.FxRateSource), nameof(ComplianceDailyLimitReservation.AcceptedAtUtc)
        })
            b.Property(name).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
    }
}
