using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KorridorX.Migrations
{
    /// <inheritdoc />
    public partial class AutomaticDailyLimitsAndCustomerExclusions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ExclusionId",
                table: "ComplianceDailyLimitReservations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ExclusionRevision",
                table: "ComplianceDailyLimitReservations",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ComplianceDailyLimitExclusions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SubjectType = table.Column<int>(type: "integer", nullable: false),
                    SubjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantBusinessProfileId = table.Column<Guid>(type: "uuid", nullable: true),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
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
                    table.PrimaryKey("PK_ComplianceDailyLimitExclusions", x => x.Id);
                    table.CheckConstraint("CK_DailyLimitExclusions_Actor", "NOT \"IsActive\" OR (\"CreatedByUserId\" IS NOT NULL AND \"CreatedByUserId\" <> '00000000-0000-0000-0000-000000000000'::uuid)");
                    table.CheckConstraint("CK_DailyLimitExclusions_Revision", "\"Revision\" >= 1");
                    table.CheckConstraint("CK_DailyLimitExclusions_Subject", "\"SubjectId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND ((\"SubjectType\" = 1 AND \"TenantBusinessProfileId\" IS NULL) OR (\"SubjectType\" = 2 AND \"TenantBusinessProfileId\" IS NOT NULL AND \"TenantBusinessProfileId\" = \"SubjectId\") OR (\"SubjectType\" = 3 AND \"TenantBusinessProfileId\" IS NOT NULL AND \"TenantBusinessProfileId\" <> '00000000-0000-0000-0000-000000000000'::uuid))");
                    table.ForeignKey(
                        name: "FK_ComplianceDailyLimitExclusions_BusinessProfiles_TenantBusin~",
                        column: x => x.TenantBusinessProfileId,
                        principalTable: "BusinessProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDailyLimitReservations_ExclusionId",
                table: "ComplianceDailyLimitReservations",
                column: "ExclusionId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_DailyLimitReservations_Exclusion",
                table: "ComplianceDailyLimitReservations",
                sql: "(\"ExclusionId\" IS NULL AND \"ExclusionRevision\" IS NULL) OR (\"ExclusionId\" IS NOT NULL AND \"ExclusionRevision\" IS NOT NULL AND \"ExclusionRevision\" >= 1)");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDailyLimitExclusions_IsActive_CreatedAt",
                table: "ComplianceDailyLimitExclusions",
                columns: new[] { "IsActive", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDailyLimitExclusions_TenantBusinessProfileId",
                table: "ComplianceDailyLimitExclusions",
                column: "TenantBusinessProfileId");

            migrationBuilder.CreateIndex(
                name: "UX_DailyLimitExclusions_Subject",
                table: "ComplianceDailyLimitExclusions",
                columns: new[] { "SubjectType", "SubjectId" },
                unique: true);

            // Exact normalized email lookup for the sparse exception editor.
            // No customer backfill and no wildcard/prefix scan is needed.
            migrationBuilder.Sql("""
                CREATE INDEX "IX_CustomerProfiles_ExclusionEmail" ON "CustomerProfiles" (upper(btrim("Email"))) WHERE NOT "IsDeleted" AND "Email" IS NOT NULL;
                CREATE INDEX "IX_BusinessProfiles_ExclusionEmail" ON "BusinessProfiles" (upper(btrim("ContactEmail"))) WHERE NOT "IsDeleted" AND "ContactEmail" IS NOT NULL;
                CREATE INDEX "IX_BusinessCustomers_ExclusionEmail" ON "BusinessCustomers" (upper(btrim("Email"))) WHERE NOT "IsDeleted" AND "Email" IS NOT NULL;
                """);

            migrationBuilder.AddForeignKey(
                name: "FK_ComplianceDailyLimitReservations_ComplianceDailyLimitExclus~",
                table: "ComplianceDailyLimitReservations",
                column: "ExclusionId",
                principalTable: "ComplianceDailyLimitExclusions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP INDEX "IX_CustomerProfiles_ExclusionEmail";
                DROP INDEX "IX_BusinessProfiles_ExclusionEmail";
                DROP INDEX "IX_BusinessCustomers_ExclusionEmail";
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_ComplianceDailyLimitReservations_ComplianceDailyLimitExclus~",
                table: "ComplianceDailyLimitReservations");

            migrationBuilder.DropTable(
                name: "ComplianceDailyLimitExclusions");

            migrationBuilder.DropIndex(
                name: "IX_ComplianceDailyLimitReservations_ExclusionId",
                table: "ComplianceDailyLimitReservations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DailyLimitReservations_Exclusion",
                table: "ComplianceDailyLimitReservations");

            migrationBuilder.DropColumn(
                name: "ExclusionId",
                table: "ComplianceDailyLimitReservations");

            migrationBuilder.DropColumn(
                name: "ExclusionRevision",
                table: "ComplianceDailyLimitReservations");
        }
    }
}
