using System.Data;
using KorridorX.Data;
using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using KorridorX.Models.Enums;
using KorridorX.Models.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace KorridorX.Tests;

// Metadata-only: no host, database fixture, connection open or provider request.
public sealed class BusinessOwnerSignaModelTests
{
    private static AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql("Host=127.0.0.1;Database=korridorx_model_only;Username=model_only").Options);

    private static IEntityType Entity(AppDbContext context) =>
        context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(BusinessOwnerSignaAttempt))!;

    [Fact]
    public void New_owner_attempt_awaits_provider_session_and_claims_no_identity_approval()
    {
        var attempt = new BusinessOwnerSignaAttempt();
        Assert.Equal(BusinessOwnerSignaCoordinationStatus.AwaitingProviderSession, attempt.CoordinationStatus);
        Assert.Null(attempt.ProviderSessionId);
        Assert.Null(attempt.SessionStatus);
        Assert.Null(attempt.VerifiedAtUtc);
        Assert.Null(attempt.CompletedAtUtc);
        Assert.Null(attempt.BoundAtUtc);
        Assert.Null(attempt.HandoffRecordedAtUtc);
        Assert.Null(attempt.OperationLeaseOwner);
        Assert.Null(attempt.OperationLeaseUntilUtc);
        Assert.True(attempt.IsCurrent);
        Assert.Equal(1, attempt.AttemptNumber);
        Assert.Equal(1L, attempt.Revision);
    }

    [Fact]
    public void Owner_evidence_uses_a_separate_table_and_does_not_inherit_individual_financial_association()
    {
        using var context = Context();
        var entity = Entity(context);
        Assert.Equal("BusinessOwnerSignaAttempts", entity.GetTableName());
        Assert.NotEqual(context.Model.FindEntityType(typeof(SignaVerificationAttempt))!.GetTableName(), entity.GetTableName());
        var names = entity.GetProperties().Select(x => x.Name).ToArray();
        Assert.DoesNotContain("CustomerProfileId", names);
        Assert.DoesNotContain("KycApplicationId", names);
        Assert.DoesNotContain("AssociationStatus", names);
        Assert.DoesNotContain("AssociatedAtUtc", names);
    }

    [Fact]
    public void One_current_owner_attempt_cannot_be_reset_by_soft_deleting_history()
    {
        using var context = Context();
        var index = Assert.Single(Entity(context).GetIndexes(), x => x.GetDatabaseName() == "UX_OwnerSignaAttempts_CurrentOwner");
        Assert.True(index.IsUnique);
        Assert.Equal(new[] { "BusinessBeneficialOwnerId" }, index.Properties.Select(x => x.Name));
        Assert.Equal("\"IsCurrent\" = TRUE", index.GetFilter());
        Assert.DoesNotContain("IsDeleted", index.GetFilter()!);
    }

    [Theory]
    [InlineData("UX_OwnerSignaAttempts_OwnerAttempt", "BusinessBeneficialOwnerId,AttemptNumber")]
    [InlineData("UX_OwnerSignaAttempts_ConnectionReference", "ProviderCode,ConnectionFingerprint,CustomerReference")]
    [InlineData("UX_OwnerSignaAttempts_ConnectionSession", "ProviderCode,ConnectionFingerprint,ProviderSessionId")]
    public void Retained_attempt_and_provider_keys_cannot_be_reused(string name, string fields)
    {
        using var context = Context();
        var index = Assert.Single(Entity(context).GetIndexes(), x => x.GetDatabaseName() == name);
        Assert.True(index.IsUnique);
        Assert.Equal(fields.Split(','), index.Properties.Select(x => x.Name));
        Assert.DoesNotContain("IsDeleted", index.GetFilter() ?? "");
    }

    [Fact]
    public void Unbound_attempts_do_not_compete_for_a_null_provider_session()
    {
        using var context = Context();
        var index = Assert.Single(Entity(context).GetIndexes(), x => x.GetDatabaseName() == "UX_OwnerSignaAttempts_ConnectionSession");
        Assert.Equal("\"ProviderSessionId\" IS NOT NULL", index.GetFilter());
        Assert.True(Entity(context).FindProperty("ProviderSessionId")!.IsNullable);
        Assert.True(Entity(context).FindProperty("SessionStatus")!.IsNullable);
    }

    [Theory]
    [InlineData(typeof(BusinessKybApplication), "BusinessKybApplicationId", true)]
    [InlineData(typeof(BusinessProfile), "BusinessProfileId", true)]
    [InlineData(typeof(BusinessBeneficialOwner), "BusinessBeneficialOwnerId", true)]
    [InlineData(typeof(ProviderCustomer), "ProviderCustomerMappingId", true)]
    [InlineData(typeof(ComplianceCase), "ComplianceCaseId", false)]
    public void Company_owner_mapping_and_case_are_separate_restricted_foreign_keys(Type principal, string field, bool required)
    {
        using var context = Context();
        var fk = Assert.Single(Entity(context).GetForeignKeys(), x => x.Properties.Single().Name == field);
        Assert.Equal(principal, fk.PrincipalEntityType.ClrType);
        Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior);
        Assert.Equal(required, fk.IsRequired);
    }

    [Fact]
    public void Local_owner_and_provider_owner_identifiers_are_not_interchangeable()
    {
        using var context = Context();
        var entity = Entity(context);
        Assert.Equal(typeof(Guid), entity.FindProperty("BusinessBeneficialOwnerId")!.ClrType);
        Assert.Equal(typeof(Guid), entity.FindProperty("BusinessProfileId")!.ClrType);
        Assert.Equal(typeof(Guid), entity.FindProperty("ProviderCustomerMappingId")!.ClrType);
        Assert.Equal(typeof(string), entity.FindProperty("ProviderOwnerId")!.ClrType);
        Assert.Equal(typeof(string), entity.FindProperty("ProviderCustomerId")!.ClrType);
        Assert.Equal(typeof(string), entity.FindProperty("ProviderSessionId")!.ClrType);
    }

    [Fact]
    public void Long_revision_guards_conditional_claims_and_provider_outcome_updates()
    {
        using var context = Context();
        var revision = Entity(context).FindProperty("Revision")!;
        Assert.Equal(typeof(long), revision.ClrType);
        Assert.True(revision.IsConcurrencyToken);
        Assert.Equal(1L, revision.GetDefaultValue());
    }

    [Theory]
    [InlineData("BusinessKybApplicationId")]
    [InlineData("BusinessProfileId")]
    [InlineData("BusinessBeneficialOwnerId")]
    [InlineData("ProviderCustomerMappingId")]
    [InlineData("ProviderCode")]
    [InlineData("ProviderCustomerId")]
    [InlineData("ProviderOwnerId")]
    [InlineData("OriginalOwnerProviderStatus")]
    [InlineData("ConnectionFingerprint")]
    [InlineData("ProviderBusinessId")]
    [InlineData("CustomerReference")]
    [InlineData("AttemptNumber")]
    [InlineData("OwnerSnapshotFingerprint")]
    [InlineData("BusinessSnapshotFingerprint")]
    [InlineData("FullDocumentHash")]
    [InlineData("ProtectedDocumentHashKey")]
    [InlineData("RequirementsJson")]
    public void Persisted_company_owner_and_expected_evidence_cannot_be_rewritten(string field)
    {
        using var context = Context();
        Assert.Equal(PropertySaveBehavior.Throw, Entity(context).FindProperty(field)!.GetAfterSaveBehavior());
    }

    [Theory]
    [InlineData("ProviderCustomerId", 150)]
    [InlineData("ProviderOwnerId", 150)]
    [InlineData("OriginalOwnerProviderStatus", 50)]
    [InlineData("ConnectionFingerprint", 64)]
    [InlineData("ProviderBusinessId", 64)]
    [InlineData("ProviderSessionId", 64)]
    [InlineData("CustomerReference", 100)]
    [InlineData("OwnerSnapshotFingerprint", 64)]
    [InlineData("BusinessSnapshotFingerprint", 64)]
    [InlineData("FullDocumentHash", 64)]
    [InlineData("ProtectedDocumentHashKey", 1024)]
    [InlineData("HandoffPreparationReason", 1000)]
    [InlineData("HandoffReference", 200)]
    [InlineData("HandoffReason", 1000)]
    [InlineData("BindReason", 1000)]
    [InlineData("SupersedeReason", 1000)]
    [InlineData("RejectionType", 16)]
    [InlineData("SafeRejectionReason", 1000)]
    [InlineData("AmlStatus", 32)]
    [InlineData("LastErrorCode", 100)]
    [InlineData("SafeLastError", 1000)]
    [InlineData("OperationLeasePurpose", 32)]
    public void Provider_binding_audit_and_restricted_diagnostics_have_explicit_bounds(string field, int maximum)
    {
        using var context = Context();
        Assert.Equal(maximum, Entity(context).FindProperty(field)!.GetMaxLength());
    }

    [Theory]
    [InlineData("ProviderCustomerId")]
    [InlineData("ProviderOwnerId")]
    [InlineData("OriginalOwnerProviderStatus")]
    [InlineData("ConnectionFingerprint")]
    [InlineData("ProviderBusinessId")]
    [InlineData("CustomerReference")]
    [InlineData("OwnerSnapshotFingerprint")]
    [InlineData("BusinessSnapshotFingerprint")]
    [InlineData("FullDocumentHash")]
    [InlineData("ProtectedDocumentHashKey")]
    public void Request_requires_actual_company_owner_binding_and_protected_snapshot(string field)
    {
        using var context = Context();
        Assert.False(Entity(context).FindProperty(field)!.IsNullable);
    }

    [Theory]
    [InlineData("RequirementsJson")]
    [InlineData("AmlMatchTypesJson")]
    public void Required_checks_and_restricted_match_types_are_json_arrays(string field)
    {
        using var context = Context();
        var property = Entity(context).FindProperty(field)!;
        Assert.Equal("jsonb", property.GetColumnType());
        Assert.False(property.IsNullable);
    }

    [Theory]
    [InlineData("CK_OwnerSignaAttempts_Counts")]
    [InlineData("CK_OwnerSignaAttempts_Provider")]
    [InlineData("CK_OwnerSignaAttempts_CoordinationState")]
    [InlineData("CK_OwnerSignaAttempts_SessionState")]
    [InlineData("CK_OwnerSignaAttempts_References")]
    [InlineData("CK_OwnerSignaAttempts_Fingerprints")]
    [InlineData("CK_OwnerSignaAttempts_ProtectedKey")]
    [InlineData("CK_OwnerSignaAttempts_Requirements")]
    [InlineData("CK_OwnerSignaAttempts_AmlShape")]
    [InlineData("CK_OwnerSignaAttempts_AmlState")]
    [InlineData("CK_OwnerSignaAttempts_Rejection")]
    [InlineData("CK_OwnerSignaAttempts_Lease")]
    [InlineData("CK_OwnerSignaAttempts_HandoffPrepared")]
    [InlineData("CK_OwnerSignaAttempts_HandoffRecorded")]
    [InlineData("CK_OwnerSignaAttempts_SessionBinding")]
    [InlineData("CK_OwnerSignaAttempts_BoundStage")]
    [InlineData("CK_OwnerSignaAttempts_Superseded")]
    [InlineData("CK_OwnerSignaAttempts_Verified")]
    public void Database_model_guards_binding_audit_and_coordination(string name)
    {
        using var context = Context();
        Assert.Contains(Entity(context).GetCheckConstraints(), x => x.Name == name);
    }

    [Fact]
    public void Database_defaults_preserve_unbound_coordination_without_manufacturing_an_outcome()
    {
        using var context = Context();
        var entity = Entity(context);
        Assert.Equal(BusinessOwnerSignaCoordinationStatus.AwaitingProviderSession, entity.FindProperty("CoordinationStatus")!.GetDefaultValue());
        Assert.Null(entity.FindProperty("SessionStatus")!.FindAnnotation(RelationalAnnotationNames.DefaultValue));
        Assert.Equal(true, entity.FindProperty("IsCurrent")!.GetDefaultValue());
        Assert.Equal(ProviderCode.Blaaiz, entity.FindProperty("ProviderCode")!.GetDefaultValue());
    }

    [Fact]
    public void No_raw_identity_document_or_hosted_bearer_value_is_persisted()
    {
        using var context = Context();
        var names = Entity(context).GetProperties().Select(x => x.Name).ToArray();
        Assert.DoesNotContain(names, x => x.Contains("Url", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, x => x.Contains("Token", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, x => x.Contains("IdentityNumber", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("FirstName", names);
        Assert.DoesNotContain("DateOfBirth", names);
        Assert.DoesNotContain("CreateRequestJson", names);
        Assert.Contains("VerificationLinkExpiresAtUtc", names);
        Assert.Contains("ProtectedDocumentHashKey", names);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }
}
