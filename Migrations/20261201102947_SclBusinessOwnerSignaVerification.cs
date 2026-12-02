using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KorridorX.Migrations
{
    /// <inheritdoc />
    public partial class SclBusinessOwnerSignaVerification : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BusinessOwnerSignaAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BusinessKybApplicationId = table.Column<Guid>(type: "uuid", nullable: false),
                    BusinessProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    BusinessBeneficialOwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProviderCustomerMappingId = table.Column<Guid>(type: "uuid", nullable: false),
                    ComplianceCaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProviderCode = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    ProviderCustomerId = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    ProviderOwnerId = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    OriginalOwnerProviderStatus = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    ConnectionFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ProviderBusinessId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CustomerReference = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    AttemptNumber = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    IsCurrent = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    OwnerSnapshotFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    BusinessSnapshotFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FullDocumentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ProtectedDocumentHashKey = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    RequirementsJson = table.Column<string>(type: "jsonb", nullable: false),
                    ProviderSessionId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SessionStatus = table.Column<int>(type: "integer", nullable: true),
                    CoordinationStatus = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    HandoffPreparedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    HandoffPreparedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HandoffPreparationReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    HandoffRecordedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    HandoffRecordedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HandoffReference = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    HandoffReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    BoundByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    BoundAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    BindReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    SupersededByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    SupersededAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SupersedeReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    SessionCreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SessionExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    VerificationLinkExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    VerifiedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastReconciledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextReconcileAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastProviderEventAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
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
                    table.PrimaryKey("PK_BusinessOwnerSignaAttempts", x => x.Id);
                    table.CheckConstraint("CK_OwnerSignaAttempts_AmlShape", "jsonb_typeof(\"AmlMatchTypesJson\") = 'array'");
                    table.CheckConstraint("CK_OwnerSignaAttempts_AmlState", "\"AmlStatus\" IS NULL OR \"AmlStatus\" IN ('PENDING', 'CLEAR', 'MATCH', 'NOT_PERFORMED', 'UNKNOWN')");
                    table.CheckConstraint("CK_OwnerSignaAttempts_BoundStage", "(\"CoordinationStatus\" <> 2 OR \"HandoffRecordedAtUtc\" IS NOT NULL) AND (\"CoordinationStatus\" NOT IN (3, 4) OR \"ProviderSessionId\" IS NOT NULL)");
                    table.CheckConstraint("CK_OwnerSignaAttempts_CoordinationState", "\"CoordinationStatus\" IN (1, 2, 3, 4, 5, 6, 7)");
                    table.CheckConstraint("CK_OwnerSignaAttempts_Counts", "\"AttemptNumber\" >= 1 AND \"Revision\" >= 1 AND \"RetryCount\" >= 0");
                    table.CheckConstraint("CK_OwnerSignaAttempts_Fingerprints", "\"ConnectionFingerprint\" ~ '^[A-Fa-f0-9]{64}$' AND \"OwnerSnapshotFingerprint\" ~ '^[A-Fa-f0-9]{64}$' AND \"BusinessSnapshotFingerprint\" ~ '^[A-Fa-f0-9]{64}$' AND \"FullDocumentHash\" ~ '^[A-Fa-f0-9]{64}$'");
                    table.CheckConstraint("CK_OwnerSignaAttempts_HandoffPrepared", "(\"HandoffPreparedAtUtc\" IS NULL AND \"HandoffPreparedByUserId\" IS NULL AND \"HandoffPreparationReason\" IS NULL) OR (\"HandoffPreparedAtUtc\" IS NOT NULL AND \"HandoffPreparedByUserId\" IS NOT NULL AND \"HandoffPreparedByUserId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"HandoffPreparationReason\" IS NOT NULL AND length(trim(\"HandoffPreparationReason\")) > 0)");
                    table.CheckConstraint("CK_OwnerSignaAttempts_HandoffRecorded", "(\"HandoffRecordedAtUtc\" IS NULL AND \"HandoffRecordedByUserId\" IS NULL AND \"HandoffReference\" IS NULL AND \"HandoffReason\" IS NULL) OR (\"HandoffRecordedAtUtc\" IS NOT NULL AND \"HandoffRecordedByUserId\" IS NOT NULL AND \"HandoffRecordedByUserId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"HandoffReference\" IS NOT NULL AND length(trim(\"HandoffReference\")) > 0 AND \"HandoffReason\" IS NOT NULL AND length(trim(\"HandoffReason\")) > 0)");
                    table.CheckConstraint("CK_OwnerSignaAttempts_Lease", "(\"OperationLeaseOwner\" IS NULL AND \"OperationLeaseUntilUtc\" IS NULL AND \"OperationLeasePurpose\" IS NULL) OR (\"OperationLeaseOwner\" IS NOT NULL AND \"OperationLeaseOwner\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"OperationLeaseUntilUtc\" IS NOT NULL AND \"OperationLeasePurpose\" IS NOT NULL AND length(trim(\"OperationLeasePurpose\")) > 0)");
                    table.CheckConstraint("CK_OwnerSignaAttempts_ProtectedKey", "length(trim(\"ProtectedDocumentHashKey\")) > 0");
                    table.CheckConstraint("CK_OwnerSignaAttempts_Provider", "\"ProviderCode\" = 1");
                    table.CheckConstraint("CK_OwnerSignaAttempts_References", "length(trim(\"ProviderBusinessId\")) > 0 AND length(trim(\"ProviderCustomerId\")) > 0 AND length(trim(\"ProviderOwnerId\")) > 0 AND length(trim(\"OriginalOwnerProviderStatus\")) > 0 AND length(trim(\"CustomerReference\")) > 0");
                    table.CheckConstraint("CK_OwnerSignaAttempts_Rejection", "\"RejectionType\" IS NULL OR \"RejectionType\" IN ('FINAL', 'RETRYABLE')");
                    table.CheckConstraint("CK_OwnerSignaAttempts_Requirements", "CASE WHEN jsonb_typeof(\"RequirementsJson\") = 'array' THEN jsonb_array_length(\"RequirementsJson\") BETWEEN 1 AND 5 ELSE FALSE END");
                    table.CheckConstraint("CK_OwnerSignaAttempts_SessionBinding", "(\"ProviderSessionId\" IS NULL AND \"SessionStatus\" IS NULL AND \"BoundAtUtc\" IS NULL AND \"BoundByUserId\" IS NULL AND \"BindReason\" IS NULL) OR (\"ProviderSessionId\" IS NOT NULL AND length(trim(\"ProviderSessionId\")) > 0 AND \"SessionStatus\" IS NOT NULL AND \"HandoffRecordedAtUtc\" IS NOT NULL AND \"BoundAtUtc\" IS NOT NULL AND \"BoundByUserId\" IS NOT NULL AND \"BoundByUserId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"BindReason\" IS NOT NULL AND length(trim(\"BindReason\")) > 0)");
                    table.CheckConstraint("CK_OwnerSignaAttempts_SessionState", "\"SessionStatus\" IS NULL OR \"SessionStatus\" IN (1, 2, 3, 4, 5, 6, 7, 8, 9, 99)");
                    table.CheckConstraint("CK_OwnerSignaAttempts_Superseded", "(\"CoordinationStatus\" <> 7 AND \"SupersededAtUtc\" IS NULL AND \"SupersededByUserId\" IS NULL AND \"SupersedeReason\" IS NULL) OR (\"CoordinationStatus\" = 7 AND NOT \"IsCurrent\" AND \"SupersededAtUtc\" IS NOT NULL AND \"SupersededByUserId\" IS NOT NULL AND \"SupersededByUserId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"SupersedeReason\" IS NOT NULL AND length(trim(\"SupersedeReason\")) > 0)");
                    table.CheckConstraint("CK_OwnerSignaAttempts_Verified", "\"CoordinationStatus\" <> 4 OR (\"SessionStatus\" = 5 AND \"VerifiedAtUtc\" IS NOT NULL AND \"CompletedAtUtc\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_BusinessOwnerSignaAttempts_BusinessBeneficialOwners_Busines~",
                        column: x => x.BusinessBeneficialOwnerId,
                        principalTable: "BusinessBeneficialOwners",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_BusinessOwnerSignaAttempts_BusinessKybApplications_Business~",
                        column: x => x.BusinessKybApplicationId,
                        principalTable: "BusinessKybApplications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_BusinessOwnerSignaAttempts_BusinessProfiles_BusinessProfile~",
                        column: x => x.BusinessProfileId,
                        principalTable: "BusinessProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_BusinessOwnerSignaAttempts_ComplianceCases_ComplianceCaseId",
                        column: x => x.ComplianceCaseId,
                        principalTable: "ComplianceCases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_BusinessOwnerSignaAttempts_ProviderCustomers_ProviderCustom~",
                        column: x => x.ProviderCustomerMappingId,
                        principalTable: "ProviderCustomers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BusinessOwnerSignaAttempts_BusinessKybApplicationId",
                table: "BusinessOwnerSignaAttempts",
                column: "BusinessKybApplicationId");

            migrationBuilder.CreateIndex(
                name: "IX_BusinessOwnerSignaAttempts_ComplianceCaseId",
                table: "BusinessOwnerSignaAttempts",
                column: "ComplianceCaseId");

            migrationBuilder.CreateIndex(
                name: "IX_BusinessOwnerSignaAttempts_OperationLeaseUntilUtc",
                table: "BusinessOwnerSignaAttempts",
                column: "OperationLeaseUntilUtc");

            migrationBuilder.CreateIndex(
                name: "IX_BusinessOwnerSignaAttempts_ProviderCustomerMappingId",
                table: "BusinessOwnerSignaAttempts",
                column: "ProviderCustomerMappingId");

            migrationBuilder.CreateIndex(
                name: "IX_OwnerSignaAttempts_BusinessCreated",
                table: "BusinessOwnerSignaAttempts",
                columns: new[] { "BusinessProfileId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OwnerSignaAttempts_Reconciliation",
                table: "BusinessOwnerSignaAttempts",
                columns: new[] { "IsCurrent", "NextReconcileAtUtc" });

            migrationBuilder.CreateIndex(
                name: "UX_OwnerSignaAttempts_ConnectionReference",
                table: "BusinessOwnerSignaAttempts",
                columns: new[] { "ProviderCode", "ConnectionFingerprint", "CustomerReference" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_OwnerSignaAttempts_ConnectionSession",
                table: "BusinessOwnerSignaAttempts",
                columns: new[] { "ProviderCode", "ConnectionFingerprint", "ProviderSessionId" },
                unique: true,
                filter: "\"ProviderSessionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_OwnerSignaAttempts_CurrentOwner",
                table: "BusinessOwnerSignaAttempts",
                column: "BusinessBeneficialOwnerId",
                unique: true,
                filter: "\"IsCurrent\" = TRUE");

            migrationBuilder.CreateIndex(
                name: "UX_OwnerSignaAttempts_OwnerAttempt",
                table: "BusinessOwnerSignaAttempts",
                columns: new[] { "BusinessBeneficialOwnerId", "AttemptNumber" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BusinessOwnerSignaAttempts");
        }
    }
}
