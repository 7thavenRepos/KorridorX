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
public sealed class SignaVerificationModelTests
{
    private static AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql("Host=127.0.0.1;Database=korridorx_model_only;Username=model_only").Options);

    private static IEntityType Entity(AppDbContext context) =>
        context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(SignaVerificationAttempt))!;

    [Fact]
    public void New_attempt_does_not_claim_identity_or_payment_approval()
    {
        var attempt = new SignaVerificationAttempt();
        Assert.Equal(SignaVerificationSessionStatus.Creating, attempt.SessionStatus);
        Assert.Equal(SignaCustomerAssociationStatus.NotStarted, attempt.AssociationStatus);
        Assert.Null(attempt.ProviderSessionId);
        Assert.Null(attempt.ProviderCustomerMappingId);
        Assert.Null(attempt.AssociatedAtUtc);
        Assert.Null(attempt.OperationLeaseOwner);
        Assert.Null(attempt.OperationLeaseUntilUtc);
    }

    [Fact]
    public void One_current_attempt_per_application_cannot_be_reset_by_soft_deletion()
    {
        using var context = Context();
        var index = Assert.Single(Entity(context).GetIndexes(), x => x.GetDatabaseName() == "UX_SignaAttempts_CurrentApplication");
        Assert.True(index.IsUnique);
        Assert.Equal(new[] { "KycApplicationId" }, index.Properties.Select(x => x.Name));
        Assert.Equal("\"IsCurrent\" = TRUE", index.GetFilter());
        Assert.DoesNotContain("IsDeleted", index.GetFilter()!);
    }

    [Theory]
    [InlineData("UX_SignaAttempts_ApplicationAttempt", "KycApplicationId,AttemptNumber")]
    [InlineData("UX_SignaAttempts_ConnectionIdempotency", "ProviderCode,ConnectionFingerprint,IdempotencyKey")]
    [InlineData("UX_SignaAttempts_ConnectionSession", "ProviderCode,ConnectionFingerprint,ProviderSessionId")]
    public void Attempt_session_and_recovery_keys_have_durable_unique_identity(string name, string fields)
    {
        using var context = Context();
        var index = Assert.Single(Entity(context).GetIndexes(), x => x.GetDatabaseName() == name);
        Assert.True(index.IsUnique);
        Assert.Equal(fields.Split(','), index.Properties.Select(x => x.Name));
        Assert.DoesNotContain("IsDeleted", index.GetFilter() ?? "");
    }

    [Fact]
    public void Only_a_present_session_participates_in_session_uniqueness()
    {
        using var context = Context();
        var index = Assert.Single(Entity(context).GetIndexes(), x => x.GetDatabaseName() == "UX_SignaAttempts_ConnectionSession");
        Assert.Equal("\"ProviderSessionId\" IS NOT NULL", index.GetFilter());
    }

    [Theory]
    [InlineData(typeof(KycApplication), "KycApplicationId")]
    [InlineData(typeof(CustomerProfile), "CustomerProfileId")]
    [InlineData(typeof(ProviderCustomer), "ProviderCustomerMappingId")]
    [InlineData(typeof(ComplianceCase), "ComplianceCaseId")]
    public void Identity_and_payment_records_are_separate_restricted_foreign_keys(Type principal, string field)
    {
        using var context = Context();
        var fk = Assert.Single(Entity(context).GetForeignKeys(), x => x.Properties.Single().Name == field);
        Assert.Equal(principal, fk.PrincipalEntityType.ClrType);
        Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior);
    }

    [Fact]
    public void Provider_identifiers_remain_opaque_strings_not_local_primary_keys()
    {
        using var context = Context();
        var entity = Entity(context);
        Assert.Equal(typeof(string), entity.FindProperty("ProviderSessionId")!.ClrType);
        Assert.Equal(typeof(string), entity.FindProperty("ProviderBusinessId")!.ClrType);
        Assert.Equal(typeof(string), entity.FindProperty("ProviderCustomerId")!.ClrType);
        Assert.Equal(typeof(Guid), entity.FindProperty("CustomerProfileId")!.ClrType);
        Assert.Equal(typeof(Guid), entity.FindProperty("KycApplicationId")!.ClrType);
    }

    [Fact]
    public void Revision_guards_conditional_claims_and_outcome_updates()
    {
        using var context = Context();
        var revision = Entity(context).FindProperty("Revision")!;
        Assert.True(revision.IsConcurrencyToken);
        Assert.Equal(typeof(long), revision.ClrType);
        Assert.Equal(1L, revision.GetDefaultValue());
    }

    [Theory]
    [InlineData("KycApplicationId")]
    [InlineData("CustomerProfileId")]
    [InlineData("ProviderCode")]
    [InlineData("ConnectionFingerprint")]
    [InlineData("CustomerReference")]
    [InlineData("IdempotencyKey")]
    [InlineData("AttemptNumber")]
    [InlineData("RequirementsJson")]
    [InlineData("CreateRequestJson")]
    [InlineData("CreateRequestFingerprint")]
    public void Recovery_cannot_rewrite_the_first_persisted_identity_or_create_contract(string field)
    {
        using var context = Context();
        Assert.Equal(PropertySaveBehavior.Throw, Entity(context).FindProperty(field)!.GetAfterSaveBehavior());
    }

    [Theory]
    [InlineData("ProviderCustomerId", 150)]
    [InlineData("ConnectionFingerprint", 64)]
    [InlineData("ProviderBusinessId", 64)]
    [InlineData("ProviderSessionId", 64)]
    [InlineData("CustomerReference", 100)]
    [InlineData("IdempotencyKey", 100)]
    [InlineData("CreateRequestFingerprint", 64)]
    [InlineData("RejectionType", 16)]
    [InlineData("SafeRejectionReason", 1000)]
    [InlineData("AmlStatus", 32)]
    [InlineData("LastErrorCode", 100)]
    [InlineData("SafeLastError", 1000)]
    [InlineData("OperationLeasePurpose", 32)]
    public void Provider_and_diagnostic_values_have_explicit_storage_bounds(string field, int maximum)
    {
        using var context = Context();
        Assert.Equal(maximum, Entity(context).FindProperty(field)!.GetMaxLength());
    }

    [Theory]
    [InlineData("RequirementsJson")]
    [InlineData("AmlMatchTypesJson")]
    public void Structured_evidence_is_required_json_not_a_bearer_credential(string field)
    {
        using var context = Context();
        var property = Entity(context).FindProperty(field)!;
        Assert.Equal("jsonb", property.GetColumnType());
        Assert.False(property.IsNullable);
    }

    [Fact]
    public void Exact_create_request_is_text_so_database_round_trips_preserve_its_fingerprint()
    {
        using var context = Context();
        var property = Entity(context).FindProperty("CreateRequestJson")!;
        Assert.Equal("text", property.GetColumnType());
        Assert.False(property.IsNullable);
        Assert.Equal(PropertySaveBehavior.Throw, property.GetAfterSaveBehavior());
    }

    [Theory]
    [InlineData("CK_SignaAttempts_Counts")]
    [InlineData("CK_SignaAttempts_Provider")]
    [InlineData("CK_SignaAttempts_SessionState")]
    [InlineData("CK_SignaAttempts_AssociationState")]
    [InlineData("CK_SignaAttempts_References")]
    [InlineData("CK_SignaAttempts_Fingerprints")]
    [InlineData("CK_SignaAttempts_Requirements")]
    [InlineData("CK_SignaAttempts_CreateRequest")]
    [InlineData("CK_SignaAttempts_AmlShape")]
    [InlineData("CK_SignaAttempts_AmlState")]
    [InlineData("CK_SignaAttempts_Rejection")]
    [InlineData("CK_SignaAttempts_Lease")]
    [InlineData("CK_SignaAttempts_AssociatedCustomer")]
    [InlineData("CK_SignaAttempts_SessionBinding")]
    public void Database_model_has_explicit_orchestration_guards(string name)
    {
        using var context = Context();
        Assert.Contains(Entity(context).GetCheckConstraints(), x => x.Name == name);
    }

    [Fact]
    public void Launch_bearer_values_are_not_persisted()
    {
        using var context = Context();
        var names = Entity(context).GetProperties().Select(x => x.Name).ToArray();
        Assert.DoesNotContain(names, x => x.Contains("Url", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, x => x.Contains("Token", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, x => x.Contains("Secret", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("VerificationLinkExpiresAtUtc", names);
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
    }
}
