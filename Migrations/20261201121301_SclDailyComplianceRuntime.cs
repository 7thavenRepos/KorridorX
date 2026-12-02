using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KorridorX.Migrations
{
    /// <inheritdoc />
    public partial class SclDailyComplianceRuntime : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ComplianceDailyLimitReservationId",
                table: "PayoutAttempts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LateConsumedAtUtc",
                table: "ComplianceDailyLimitReservations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OperationalReviewResolutionReason",
                table: "ComplianceDailyLimitReservations",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "OperationalReviewResolvedAtUtc",
                table: "ComplianceDailyLimitReservations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "OperationalReviewResolvedByUserId",
                table: "ComplianceDailyLimitReservations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RequiresOperationalReview",
                table: "ComplianceDailyLimitReservations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "ComplianceDailyLimitSubjectAssignments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SubjectType = table.Column<int>(type: "integer", nullable: false),
                    SubjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantBusinessProfileId = table.Column<Guid>(type: "uuid", nullable: true),
                    CustomerType = table.Column<int>(type: "integer", nullable: false),
                    JurisdictionId = table.Column<Guid>(type: "uuid", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    AssignedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    AssignedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AssignmentReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    EvidenceReference = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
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
                    table.PrimaryKey("PK_ComplianceDailyLimitSubjectAssignments", x => x.Id);
                    table.CheckConstraint("CK_DailyLimitAssignments_Review", "NOT \"IsActive\" OR (\"AssignedByUserId\" IS NOT NULL AND \"AssignedByUserId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"AssignedAtUtc\" IS NOT NULL AND \"AssignmentReason\" IS NOT NULL AND length(trim(\"AssignmentReason\")) > 0 AND \"EvidenceReference\" IS NOT NULL AND length(trim(\"EvidenceReference\")) > 0)");
                    table.CheckConstraint("CK_DailyLimitAssignments_Subject", "(\"SubjectType\" = 1 AND \"TenantBusinessProfileId\" IS NULL AND \"CustomerType\" = 1) OR (\"SubjectType\" = 2 AND \"TenantBusinessProfileId\" = \"SubjectId\" AND \"TenantBusinessProfileId\" IS NOT NULL AND \"CustomerType\" = 2) OR (\"SubjectType\" = 3 AND \"TenantBusinessProfileId\" IS NOT NULL AND \"CustomerType\" IN (1, 2))");
                    table.CheckConstraint("CK_DailyLimitAssignments_SubjectId", "\"SubjectId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"Revision\" >= 1");
                    table.ForeignKey(
                        name: "FK_ComplianceDailyLimitSubjectAssignments_BusinessProfiles_Ten~",
                        column: x => x.TenantBusinessProfileId,
                        principalTable: "BusinessProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ComplianceDailyLimitSubjectAssignments_ComplianceJurisdicti~",
                        column: x => x.JurisdictionId,
                        principalTable: "ComplianceJurisdictions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PayoutAttempts_ComplianceDailyLimitReservationId",
                table: "PayoutAttempts",
                column: "ComplianceDailyLimitReservationId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PayoutAttempts_DailyLimitReceipt",
                table: "PayoutAttempts",
                sql: "\"ComplianceDailyLimitReservationId\" IS NULL OR \"ComplianceDailyLimitReservationId\" <> '00000000-0000-0000-0000-000000000000'::uuid");

            migrationBuilder.CreateIndex(
                name: "IX_DailyLimitReservations_OperationalReview",
                table: "ComplianceDailyLimitReservations",
                column: "UsageId",
                filter: "\"RequiresOperationalReview\" = TRUE");

            migrationBuilder.AddCheckConstraint(
                name: "CK_DailyLimitReservations_LateConsumption",
                table: "ComplianceDailyLimitReservations",
                sql: "\"LateConsumedAtUtc\" IS NULL OR (\"Status\" = 3 AND \"ReleasedAtUtc\" IS NOT NULL AND \"LateConsumedAtUtc\" >= \"ReleasedAtUtc\")");

            migrationBuilder.AddCheckConstraint(
                name: "CK_DailyLimitReservations_ReviewResolution",
                table: "ComplianceDailyLimitReservations",
                sql: "(\"OperationalReviewResolvedAtUtc\" IS NULL AND \"OperationalReviewResolvedByUserId\" IS NULL AND \"OperationalReviewResolutionReason\" IS NULL AND (\"LateConsumedAtUtc\" IS NULL OR \"RequiresOperationalReview\")) OR (NOT \"RequiresOperationalReview\" AND \"LateConsumedAtUtc\" IS NOT NULL AND \"OperationalReviewResolvedAtUtc\" IS NOT NULL AND \"OperationalReviewResolvedAtUtc\" >= \"LateConsumedAtUtc\" AND \"OperationalReviewResolvedByUserId\" IS NOT NULL AND \"OperationalReviewResolvedByUserId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"OperationalReviewResolutionReason\" IS NOT NULL AND length(trim(\"OperationalReviewResolutionReason\")) > 0)");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDailyLimitSubjectAssignments_JurisdictionId",
                table: "ComplianceDailyLimitSubjectAssignments",
                column: "JurisdictionId");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDailyLimitSubjectAssignments_TenantBusinessProfil~",
                table: "ComplianceDailyLimitSubjectAssignments",
                column: "TenantBusinessProfileId");

            migrationBuilder.CreateIndex(
                name: "UX_DailyLimitAssignments_Subject",
                table: "ComplianceDailyLimitSubjectAssignments",
                columns: new[] { "SubjectType", "SubjectId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_PayoutAttempts_ComplianceDailyLimitReservations_ComplianceD~",
                table: "PayoutAttempts",
                column: "ComplianceDailyLimitReservationId",
                principalTable: "ComplianceDailyLimitReservations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PayoutAttempts_ComplianceDailyLimitReservations_ComplianceD~",
                table: "PayoutAttempts");

            migrationBuilder.DropTable(
                name: "ComplianceDailyLimitSubjectAssignments");

            migrationBuilder.DropIndex(
                name: "IX_PayoutAttempts_ComplianceDailyLimitReservationId",
                table: "PayoutAttempts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PayoutAttempts_DailyLimitReceipt",
                table: "PayoutAttempts");

            migrationBuilder.DropIndex(
                name: "IX_DailyLimitReservations_OperationalReview",
                table: "ComplianceDailyLimitReservations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DailyLimitReservations_LateConsumption",
                table: "ComplianceDailyLimitReservations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DailyLimitReservations_ReviewResolution",
                table: "ComplianceDailyLimitReservations");

            migrationBuilder.DropColumn(
                name: "ComplianceDailyLimitReservationId",
                table: "PayoutAttempts");

            migrationBuilder.DropColumn(
                name: "LateConsumedAtUtc",
                table: "ComplianceDailyLimitReservations");

            migrationBuilder.DropColumn(
                name: "OperationalReviewResolutionReason",
                table: "ComplianceDailyLimitReservations");

            migrationBuilder.DropColumn(
                name: "OperationalReviewResolvedAtUtc",
                table: "ComplianceDailyLimitReservations");

            migrationBuilder.DropColumn(
                name: "OperationalReviewResolvedByUserId",
                table: "ComplianceDailyLimitReservations");

            migrationBuilder.DropColumn(
                name: "RequiresOperationalReview",
                table: "ComplianceDailyLimitReservations");
        }
    }
}
