using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KorridorX.Migrations
{
    /// <inheritdoc />
    public partial class SclSignaIndividualVerification : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SignaVerificationAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    KycApplicationId = table.Column<Guid>(type: "uuid", nullable: false),
                    CustomerProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderCustomerMappingId = table.Column<Guid>(type: "uuid", nullable: true),
                    ComplianceCaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProviderCode = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    ProviderCustomerId = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    ConnectionFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ProviderBusinessId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ProviderSessionId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CustomerReference = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    AttemptNumber = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    IsCurrent = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    RequirementsJson = table.Column<string>(type: "jsonb", nullable: false),
                    CreateRequestJson = table.Column<string>(type: "text", nullable: false),
                    CreateRequestFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SessionStatus = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    AssociationStatus = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    SessionCreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SessionExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    VerificationLinkExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastReconciledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextReconcileAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastProviderEventAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AssociationStartedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AssociatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RejectionType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    SafeRejectionReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    AmlStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    AmlMatchTypesJson = table.Column<string>(type: "jsonb", nullable: false),
                    LastErrorCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    SafeLastError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    RetryCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    OperationLeaseOwner = table.Column<Guid>(type: "uuid", nullable: true),
                    OperationLeaseUntilUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OperationLeasePurpose = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastUpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    IsDeleted = table.Column<bool>(type: "boolean", nullable: false),
                    DeletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    LastUpdatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    DeletedByUserId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SignaVerificationAttempts", x => x.Id);
                    table.CheckConstraint("CK_SignaAttempts_AmlShape", "jsonb_typeof(\"AmlMatchTypesJson\") = 'array'");
                    table.CheckConstraint("CK_SignaAttempts_AmlState", "\"AmlStatus\" IS NULL OR \"AmlStatus\" IN ('PENDING', 'CLEAR', 'MATCH', 'NOT_PERFORMED', 'UNKNOWN')");
                    table.CheckConstraint("CK_SignaAttempts_AssociatedCustomer", "\"AssociationStatus\" NOT IN (4, 7) OR (\"ProviderCustomerMappingId\" IS NOT NULL AND \"ProviderCustomerId\" IS NOT NULL AND length(trim(\"ProviderCustomerId\")) > 0 AND \"AssociatedAtUtc\" IS NOT NULL)");
                    table.CheckConstraint("CK_SignaAttempts_AssociationState", "\"AssociationStatus\" IN (1, 2, 3, 4, 5, 6, 7, 8)");
                    table.CheckConstraint("CK_SignaAttempts_Counts", "\"AttemptNumber\" >= 1 AND \"Revision\" >= 1 AND \"RetryCount\" >= 0");
                    table.CheckConstraint("CK_SignaAttempts_CreateRequest", "jsonb_typeof(\"CreateRequestJson\"::jsonb) = 'object'");
                    table.CheckConstraint("CK_SignaAttempts_Fingerprints", "\"ConnectionFingerprint\" ~ '^[A-Fa-f0-9]{64}$' AND \"CreateRequestFingerprint\" ~ '^[A-Fa-f0-9]{64}$'");
                    table.CheckConstraint("CK_SignaAttempts_Lease", "(\"OperationLeaseOwner\" IS NULL AND \"OperationLeaseUntilUtc\" IS NULL AND \"OperationLeasePurpose\" IS NULL) OR (\"OperationLeaseOwner\" IS NOT NULL AND \"OperationLeaseOwner\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"OperationLeaseUntilUtc\" IS NOT NULL AND \"OperationLeasePurpose\" IS NOT NULL AND length(trim(\"OperationLeasePurpose\")) > 0)");
                    table.CheckConstraint("CK_SignaAttempts_Provider", "\"ProviderCode\" = 1");
                    table.CheckConstraint("CK_SignaAttempts_References", "length(trim(\"CustomerReference\")) > 0 AND length(trim(\"IdempotencyKey\")) > 0");
                    table.CheckConstraint("CK_SignaAttempts_Rejection", "\"RejectionType\" IS NULL OR \"RejectionType\" IN ('FINAL', 'RETRYABLE')");
                    table.CheckConstraint("CK_SignaAttempts_Requirements", "CASE WHEN jsonb_typeof(\"RequirementsJson\") = 'array' THEN jsonb_array_length(\"RequirementsJson\") BETWEEN 1 AND 5 ELSE FALSE END");
                    table.CheckConstraint("CK_SignaAttempts_SessionBinding", "\"ProviderSessionId\" IS NULL OR (length(trim(\"ProviderSessionId\")) > 0 AND \"ProviderBusinessId\" IS NOT NULL AND length(trim(\"ProviderBusinessId\")) > 0)");
                    table.CheckConstraint("CK_SignaAttempts_SessionState", "\"SessionStatus\" IN (1, 2, 3, 4, 5, 6, 7, 8, 9, 99)");
                    table.ForeignKey(
                        name: "FK_SignaVerificationAttempts_ComplianceCases_ComplianceCaseId",
                        column: x => x.ComplianceCaseId,
                        principalTable: "ComplianceCases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SignaVerificationAttempts_CustomerProfiles_CustomerProfileId",
                        column: x => x.CustomerProfileId,
                        principalTable: "CustomerProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SignaVerificationAttempts_KycApplications_KycApplicationId",
                        column: x => x.KycApplicationId,
                        principalTable: "KycApplications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SignaVerificationAttempts_ProviderCustomers_ProviderCustome~",
                        column: x => x.ProviderCustomerMappingId,
                        principalTable: "ProviderCustomers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SignaAttempts_CustomerCreated",
                table: "SignaVerificationAttempts",
                columns: new[] { "CustomerProfileId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_SignaAttempts_Reconciliation",
                table: "SignaVerificationAttempts",
                columns: new[] { "IsCurrent", "NextReconcileAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SignaVerificationAttempts_ComplianceCaseId",
                table: "SignaVerificationAttempts",
                column: "ComplianceCaseId");

            migrationBuilder.CreateIndex(
                name: "IX_SignaVerificationAttempts_OperationLeaseUntilUtc",
                table: "SignaVerificationAttempts",
                column: "OperationLeaseUntilUtc");

            migrationBuilder.CreateIndex(
                name: "IX_SignaVerificationAttempts_ProviderCustomerMappingId",
                table: "SignaVerificationAttempts",
                column: "ProviderCustomerMappingId");

            migrationBuilder.CreateIndex(
                name: "UX_SignaAttempts_ApplicationAttempt",
                table: "SignaVerificationAttempts",
                columns: new[] { "KycApplicationId", "AttemptNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_SignaAttempts_ConnectionIdempotency",
                table: "SignaVerificationAttempts",
                columns: new[] { "ProviderCode", "ConnectionFingerprint", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_SignaAttempts_ConnectionSession",
                table: "SignaVerificationAttempts",
                columns: new[] { "ProviderCode", "ConnectionFingerprint", "ProviderSessionId" },
                unique: true,
                filter: "\"ProviderSessionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_SignaAttempts_CurrentApplication",
                table: "SignaVerificationAttempts",
                column: "KycApplicationId",
                unique: true,
                filter: "\"IsCurrent\" = TRUE");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SignaVerificationAttempts");
        }
    }
}
