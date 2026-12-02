using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using KorridorX.Models.Enums;
using KorridorX.Models.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace KorridorX.Data.Configurations;

public sealed class BusinessOwnerSignaAttemptConfiguration : IEntityTypeConfiguration<BusinessOwnerSignaAttempt>
{
    public void Configure(EntityTypeBuilder<BusinessOwnerSignaAttempt> b)
    {
        b.ToTable("BusinessOwnerSignaAttempts", t =>
        {
            t.HasCheckConstraint("CK_OwnerSignaAttempts_Counts", "\"AttemptNumber\" >= 1 AND \"Revision\" >= 1 AND \"RetryCount\" >= 0");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_Provider", "\"ProviderCode\" = 1");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_CoordinationState", "\"CoordinationStatus\" IN (1, 2, 3, 4, 5, 6, 7)");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_SessionState", "\"SessionStatus\" IS NULL OR \"SessionStatus\" IN (1, 2, 3, 4, 5, 6, 7, 8, 9, 99)");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_References", "length(trim(\"ProviderBusinessId\")) > 0 AND length(trim(\"ProviderCustomerId\")) > 0 AND length(trim(\"ProviderOwnerId\")) > 0 AND length(trim(\"OriginalOwnerProviderStatus\")) > 0 AND length(trim(\"CustomerReference\")) > 0");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_Fingerprints", "\"ConnectionFingerprint\" ~ '^[A-Fa-f0-9]{64}$' AND \"OwnerSnapshotFingerprint\" ~ '^[A-Fa-f0-9]{64}$' AND \"BusinessSnapshotFingerprint\" ~ '^[A-Fa-f0-9]{64}$' AND \"FullDocumentHash\" ~ '^[A-Fa-f0-9]{64}$'");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_ProtectedKey", "length(trim(\"ProtectedDocumentHashKey\")) > 0");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_Requirements", "CASE WHEN jsonb_typeof(\"RequirementsJson\") = 'array' THEN jsonb_array_length(\"RequirementsJson\") BETWEEN 1 AND 5 ELSE FALSE END");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_AmlShape", "jsonb_typeof(\"AmlMatchTypesJson\") = 'array'");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_AmlState", "\"AmlStatus\" IS NULL OR \"AmlStatus\" IN ('PENDING', 'CLEAR', 'MATCH', 'NOT_PERFORMED', 'UNKNOWN')");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_Rejection", "\"RejectionType\" IS NULL OR \"RejectionType\" IN ('FINAL', 'RETRYABLE')");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_Lease", "(\"OperationLeaseOwner\" IS NULL AND \"OperationLeaseUntilUtc\" IS NULL AND \"OperationLeasePurpose\" IS NULL) OR (\"OperationLeaseOwner\" IS NOT NULL AND \"OperationLeaseOwner\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"OperationLeaseUntilUtc\" IS NOT NULL AND \"OperationLeasePurpose\" IS NOT NULL AND length(trim(\"OperationLeasePurpose\")) > 0)");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_HandoffPrepared", "(\"HandoffPreparedAtUtc\" IS NULL AND \"HandoffPreparedByUserId\" IS NULL AND \"HandoffPreparationReason\" IS NULL) OR (\"HandoffPreparedAtUtc\" IS NOT NULL AND \"HandoffPreparedByUserId\" IS NOT NULL AND \"HandoffPreparedByUserId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"HandoffPreparationReason\" IS NOT NULL AND length(trim(\"HandoffPreparationReason\")) > 0)");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_HandoffRecorded", "(\"HandoffRecordedAtUtc\" IS NULL AND \"HandoffRecordedByUserId\" IS NULL AND \"HandoffReference\" IS NULL AND \"HandoffReason\" IS NULL) OR (\"HandoffRecordedAtUtc\" IS NOT NULL AND \"HandoffRecordedByUserId\" IS NOT NULL AND \"HandoffRecordedByUserId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"HandoffReference\" IS NOT NULL AND length(trim(\"HandoffReference\")) > 0 AND \"HandoffReason\" IS NOT NULL AND length(trim(\"HandoffReason\")) > 0)");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_SessionBinding", "(\"ProviderSessionId\" IS NULL AND \"SessionStatus\" IS NULL AND \"BoundAtUtc\" IS NULL AND \"BoundByUserId\" IS NULL AND \"BindReason\" IS NULL) OR (\"ProviderSessionId\" IS NOT NULL AND length(trim(\"ProviderSessionId\")) > 0 AND \"SessionStatus\" IS NOT NULL AND \"HandoffRecordedAtUtc\" IS NOT NULL AND \"BoundAtUtc\" IS NOT NULL AND \"BoundByUserId\" IS NOT NULL AND \"BoundByUserId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"BindReason\" IS NOT NULL AND length(trim(\"BindReason\")) > 0)");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_BoundStage", "(\"CoordinationStatus\" <> 2 OR \"HandoffRecordedAtUtc\" IS NOT NULL) AND (\"CoordinationStatus\" NOT IN (3, 4) OR \"ProviderSessionId\" IS NOT NULL)");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_Superseded", "(\"CoordinationStatus\" <> 7 AND \"SupersededAtUtc\" IS NULL AND \"SupersededByUserId\" IS NULL AND \"SupersedeReason\" IS NULL) OR (\"CoordinationStatus\" = 7 AND NOT \"IsCurrent\" AND \"SupersededAtUtc\" IS NOT NULL AND \"SupersededByUserId\" IS NOT NULL AND \"SupersededByUserId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"SupersedeReason\" IS NOT NULL AND length(trim(\"SupersedeReason\")) > 0)");
            t.HasCheckConstraint("CK_OwnerSignaAttempts_Verified", "\"CoordinationStatus\" <> 4 OR (\"SessionStatus\" = 5 AND \"VerifiedAtUtc\" IS NOT NULL AND \"CompletedAtUtc\" IS NOT NULL)");
        });

        // History participates in uniqueness even after soft deletion. A hidden
        // attempt must not free its session/reference or permit two current rows.
        b.HasIndex(x => x.BusinessBeneficialOwnerId).IsUnique()
            .HasFilter("\"IsCurrent\" = TRUE")
            .HasDatabaseName("UX_OwnerSignaAttempts_CurrentOwner");
        b.HasIndex(x => new { x.BusinessBeneficialOwnerId, x.AttemptNumber }).IsUnique()
            .HasDatabaseName("UX_OwnerSignaAttempts_OwnerAttempt");
        b.HasIndex(x => new { x.ProviderCode, x.ConnectionFingerprint, x.CustomerReference }).IsUnique()
            .HasDatabaseName("UX_OwnerSignaAttempts_ConnectionReference");
        b.HasIndex(x => new { x.ProviderCode, x.ConnectionFingerprint, x.ProviderSessionId }).IsUnique()
            .HasFilter("\"ProviderSessionId\" IS NOT NULL")
            .HasDatabaseName("UX_OwnerSignaAttempts_ConnectionSession");
        b.HasIndex(x => new { x.BusinessProfileId, x.CreatedAt })
            .HasDatabaseName("IX_OwnerSignaAttempts_BusinessCreated");
        b.HasIndex(x => new { x.IsCurrent, x.NextReconcileAtUtc })
            .HasDatabaseName("IX_OwnerSignaAttempts_Reconciliation");
        b.HasIndex(x => x.OperationLeaseUntilUtc);
        b.HasIndex(x => x.ComplianceCaseId);

        // Independent foreign keys do not prove company/application/owner
        // ownership. The service validates that complete binding under a lease.
        b.HasOne<BusinessKybApplication>().WithMany().HasForeignKey(x => x.BusinessKybApplicationId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<BusinessProfile>().WithMany().HasForeignKey(x => x.BusinessProfileId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<BusinessBeneficialOwner>().WithMany().HasForeignKey(x => x.BusinessBeneficialOwnerId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ProviderCustomer>().WithMany().HasForeignKey(x => x.ProviderCustomerMappingId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ComplianceCase>().WithMany().HasForeignKey(x => x.ComplianceCaseId).OnDelete(DeleteBehavior.Restrict);

        b.Property(x => x.ProviderCode).HasDefaultValue(ProviderCode.Blaaiz);
        b.Property(x => x.ProviderCustomerId).HasMaxLength(150).IsRequired();
        b.Property(x => x.ProviderOwnerId).HasMaxLength(150).IsRequired();
        b.Property(x => x.OriginalOwnerProviderStatus).HasMaxLength(50).IsRequired();
        b.Property(x => x.ConnectionFingerprint).HasMaxLength(64).IsRequired();
        b.Property(x => x.ProviderBusinessId).HasMaxLength(64).IsRequired();
        b.Property(x => x.ProviderSessionId).HasMaxLength(64);
        b.Property(x => x.CustomerReference).HasMaxLength(100).IsRequired();
        b.Property(x => x.OwnerSnapshotFingerprint).HasMaxLength(64).IsRequired();
        b.Property(x => x.BusinessSnapshotFingerprint).HasMaxLength(64).IsRequired();
        b.Property(x => x.FullDocumentHash).HasMaxLength(64).IsRequired();
        b.Property(x => x.ProtectedDocumentHashKey).HasMaxLength(1024).IsRequired();
        b.Property(x => x.RequirementsJson).HasColumnType("jsonb").IsRequired();
        b.Property(x => x.AmlMatchTypesJson).HasColumnType("jsonb").IsRequired();
        b.Property(x => x.HandoffPreparationReason).HasMaxLength(1000);
        b.Property(x => x.HandoffReference).HasMaxLength(200);
        b.Property(x => x.HandoffReason).HasMaxLength(1000);
        b.Property(x => x.BindReason).HasMaxLength(1000);
        b.Property(x => x.SupersedeReason).HasMaxLength(1000);
        b.Property(x => x.RejectionType).HasMaxLength(16);
        b.Property(x => x.SafeRejectionReason).HasMaxLength(1000);
        b.Property(x => x.AmlStatus).HasMaxLength(32);
        b.Property(x => x.LastErrorCode).HasMaxLength(100);
        b.Property(x => x.SafeLastError).HasMaxLength(1000);
        b.Property(x => x.OperationLeasePurpose).HasMaxLength(32);
        b.Property(x => x.AttemptNumber).HasDefaultValue(1);
        b.Property(x => x.IsCurrent).HasDefaultValue(true);
        b.Property(x => x.CoordinationStatus).HasDefaultValue(BusinessOwnerSignaCoordinationStatus.AwaitingProviderSession);
        b.Property(x => x.RetryCount).HasDefaultValue(0);
        b.Property(x => x.Revision).HasDefaultValue(1L).IsConcurrencyToken();

        foreach (var name in new[]
        {
            nameof(BusinessOwnerSignaAttempt.BusinessKybApplicationId), nameof(BusinessOwnerSignaAttempt.BusinessProfileId),
            nameof(BusinessOwnerSignaAttempt.BusinessBeneficialOwnerId), nameof(BusinessOwnerSignaAttempt.ProviderCustomerMappingId),
            nameof(BusinessOwnerSignaAttempt.ProviderCode), nameof(BusinessOwnerSignaAttempt.ProviderCustomerId),
            nameof(BusinessOwnerSignaAttempt.ProviderOwnerId), nameof(BusinessOwnerSignaAttempt.OriginalOwnerProviderStatus),
            nameof(BusinessOwnerSignaAttempt.ConnectionFingerprint), nameof(BusinessOwnerSignaAttempt.ProviderBusinessId),
            nameof(BusinessOwnerSignaAttempt.CustomerReference), nameof(BusinessOwnerSignaAttempt.AttemptNumber),
            nameof(BusinessOwnerSignaAttempt.OwnerSnapshotFingerprint), nameof(BusinessOwnerSignaAttempt.BusinessSnapshotFingerprint),
            nameof(BusinessOwnerSignaAttempt.FullDocumentHash), nameof(BusinessOwnerSignaAttempt.ProtectedDocumentHashKey),
            nameof(BusinessOwnerSignaAttempt.RequirementsJson)
        })
            b.Property(name).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
    }
}
