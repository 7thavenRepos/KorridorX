using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using KorridorX.Models.Enums;
using KorridorX.Models.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace KorridorX.Data.Configurations;

public sealed class SignaVerificationAttemptConfiguration : IEntityTypeConfiguration<SignaVerificationAttempt>
{
    public void Configure(EntityTypeBuilder<SignaVerificationAttempt> b)
    {
        b.ToTable("SignaVerificationAttempts", t =>
        {
            t.HasCheckConstraint("CK_SignaAttempts_Counts", "\"AttemptNumber\" >= 1 AND \"Revision\" >= 1 AND \"RetryCount\" >= 0");
            t.HasCheckConstraint("CK_SignaAttempts_Provider", "\"ProviderCode\" = 1");
            t.HasCheckConstraint("CK_SignaAttempts_SessionState", "\"SessionStatus\" IN (1, 2, 3, 4, 5, 6, 7, 8, 9, 99)");
            t.HasCheckConstraint("CK_SignaAttempts_AssociationState", "\"AssociationStatus\" IN (1, 2, 3, 4, 5, 6, 7, 8)");
            t.HasCheckConstraint("CK_SignaAttempts_References", "length(trim(\"CustomerReference\")) > 0 AND length(trim(\"IdempotencyKey\")) > 0");
            t.HasCheckConstraint("CK_SignaAttempts_Fingerprints", "\"ConnectionFingerprint\" ~ '^[A-Fa-f0-9]{64}$' AND \"CreateRequestFingerprint\" ~ '^[A-Fa-f0-9]{64}$'");
            t.HasCheckConstraint("CK_SignaAttempts_Requirements", "CASE WHEN jsonb_typeof(\"RequirementsJson\") = 'array' THEN jsonb_array_length(\"RequirementsJson\") BETWEEN 1 AND 5 ELSE FALSE END");
            t.HasCheckConstraint("CK_SignaAttempts_CreateRequest", "jsonb_typeof(\"CreateRequestJson\"::jsonb) = 'object'");
            t.HasCheckConstraint("CK_SignaAttempts_AmlShape", "jsonb_typeof(\"AmlMatchTypesJson\") = 'array'");
            t.HasCheckConstraint("CK_SignaAttempts_AmlState", "\"AmlStatus\" IS NULL OR \"AmlStatus\" IN ('PENDING', 'CLEAR', 'MATCH', 'NOT_PERFORMED', 'UNKNOWN')");
            t.HasCheckConstraint("CK_SignaAttempts_Rejection", "\"RejectionType\" IS NULL OR \"RejectionType\" IN ('FINAL', 'RETRYABLE')");
            t.HasCheckConstraint("CK_SignaAttempts_Lease", "(\"OperationLeaseOwner\" IS NULL AND \"OperationLeaseUntilUtc\" IS NULL AND \"OperationLeasePurpose\" IS NULL) OR (\"OperationLeaseOwner\" IS NOT NULL AND \"OperationLeaseOwner\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"OperationLeaseUntilUtc\" IS NOT NULL AND \"OperationLeasePurpose\" IS NOT NULL AND length(trim(\"OperationLeasePurpose\")) > 0)");
            t.HasCheckConstraint("CK_SignaAttempts_AssociatedCustomer", "\"AssociationStatus\" NOT IN (4, 7) OR (\"ProviderCustomerMappingId\" IS NOT NULL AND \"ProviderCustomerId\" IS NOT NULL AND length(trim(\"ProviderCustomerId\")) > 0 AND \"AssociatedAtUtc\" IS NOT NULL)");
            t.HasCheckConstraint("CK_SignaAttempts_SessionBinding", "\"ProviderSessionId\" IS NULL OR (length(trim(\"ProviderSessionId\")) > 0 AND \"ProviderBusinessId\" IS NOT NULL AND length(trim(\"ProviderBusinessId\")) > 0)");
        });

        // These guards include soft-deleted rows: hiding history must not permit
        // a second current attempt or reuse a provider session/idempotency key.
        b.HasIndex(x => x.KycApplicationId).IsUnique()
            .HasFilter("\"IsCurrent\" = TRUE")
            .HasDatabaseName("UX_SignaAttempts_CurrentApplication");
        b.HasIndex(x => new { x.KycApplicationId, x.AttemptNumber }).IsUnique()
            .HasDatabaseName("UX_SignaAttempts_ApplicationAttempt");
        b.HasIndex(x => new { x.ProviderCode, x.ConnectionFingerprint, x.IdempotencyKey }).IsUnique()
            .HasDatabaseName("UX_SignaAttempts_ConnectionIdempotency");
        b.HasIndex(x => new { x.ProviderCode, x.ConnectionFingerprint, x.ProviderSessionId }).IsUnique()
            .HasFilter("\"ProviderSessionId\" IS NOT NULL")
            .HasDatabaseName("UX_SignaAttempts_ConnectionSession");
        b.HasIndex(x => new { x.CustomerProfileId, x.CreatedAt })
            .HasDatabaseName("IX_SignaAttempts_CustomerCreated");
        b.HasIndex(x => new { x.IsCurrent, x.NextReconcileAtUtc })
            .HasDatabaseName("IX_SignaAttempts_Reconciliation");
        b.HasIndex(x => x.OperationLeaseUntilUtc);
        b.HasIndex(x => x.ComplianceCaseId);

        b.HasOne<KycApplication>().WithMany().HasForeignKey(x => x.KycApplicationId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<CustomerProfile>().WithMany().HasForeignKey(x => x.CustomerProfileId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ProviderCustomer>().WithMany().HasForeignKey(x => x.ProviderCustomerMappingId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ComplianceCase>().WithMany().HasForeignKey(x => x.ComplianceCaseId).OnDelete(DeleteBehavior.Restrict);

        b.Property(x => x.ProviderCode).HasDefaultValue(ProviderCode.Blaaiz);
        b.Property(x => x.ProviderCustomerId).HasMaxLength(150);
        b.Property(x => x.ConnectionFingerprint).HasMaxLength(64).IsRequired();
        b.Property(x => x.ProviderBusinessId).HasMaxLength(64);
        b.Property(x => x.ProviderSessionId).HasMaxLength(64);
        b.Property(x => x.CustomerReference).HasMaxLength(100).IsRequired();
        b.Property(x => x.IdempotencyKey).HasMaxLength(100).IsRequired();
        b.Property(x => x.CreateRequestFingerprint).HasMaxLength(64).IsRequired();
        b.Property(x => x.RequirementsJson).HasColumnType("jsonb").IsRequired();
        // TEXT preserves exact serialized bytes across a database round trip;
        // jsonb would reorder/normalise them and invalidate the stored digest.
        b.Property(x => x.CreateRequestJson).HasColumnType("text").IsRequired();
        b.Property(x => x.AmlMatchTypesJson).HasColumnType("jsonb").IsRequired();
        b.Property(x => x.RejectionType).HasMaxLength(16);
        b.Property(x => x.SafeRejectionReason).HasMaxLength(1000);
        b.Property(x => x.AmlStatus).HasMaxLength(32);
        b.Property(x => x.LastErrorCode).HasMaxLength(100);
        b.Property(x => x.SafeLastError).HasMaxLength(1000);
        b.Property(x => x.OperationLeasePurpose).HasMaxLength(32);
        b.Property(x => x.AttemptNumber).HasDefaultValue(1);
        b.Property(x => x.IsCurrent).HasDefaultValue(true);
        b.Property(x => x.SessionStatus).HasDefaultValue(SignaVerificationSessionStatus.Creating);
        b.Property(x => x.AssociationStatus).HasDefaultValue(SignaCustomerAssociationStatus.NotStarted);
        b.Property(x => x.RetryCount).HasDefaultValue(0);
        b.Property(x => x.Revision).HasDefaultValue(1L).IsConcurrencyToken();

        // A recovered HTTP create must use the exact first persisted contract.
        // Outcome/lease columns remain mutable; identity and request inputs do not.
        foreach (var name in new[]
        {
            nameof(SignaVerificationAttempt.KycApplicationId), nameof(SignaVerificationAttempt.CustomerProfileId),
            nameof(SignaVerificationAttempt.ProviderCode), nameof(SignaVerificationAttempt.ConnectionFingerprint),
            nameof(SignaVerificationAttempt.CustomerReference), nameof(SignaVerificationAttempt.IdempotencyKey),
            nameof(SignaVerificationAttempt.AttemptNumber), nameof(SignaVerificationAttempt.RequirementsJson),
            nameof(SignaVerificationAttempt.CreateRequestJson), nameof(SignaVerificationAttempt.CreateRequestFingerprint)
        })
            b.Property(name).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
    }
}
