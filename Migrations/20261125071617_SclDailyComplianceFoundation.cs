using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KorridorX.Migrations
{
    /// <inheritdoc />
    public partial class SclDailyComplianceFoundation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ComplianceJurisdictions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Code = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    CountryCode = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    TimeZoneId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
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
                    table.PrimaryKey("PK_ComplianceJurisdictions", x => x.Id);
                    table.CheckConstraint("CK_ComplianceJurisdictions_Code", "length(trim(\"Code\")) > 0 AND length(trim(\"Name\")) > 0");
                    table.CheckConstraint("CK_ComplianceJurisdictions_Revision", "\"Revision\" >= 1");
                    table.CheckConstraint("CK_ComplianceJurisdictions_Zone", "length(trim(\"TimeZoneId\")) > 0");
                    table.ForeignKey(
                        name: "FK_ComplianceJurisdictions_Countries_CountryCode",
                        column: x => x.CountryCode,
                        principalTable: "Countries",
                        principalColumn: "Code",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ComplianceDailyLimitPolicyVersions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    JurisdictionId = table.Column<Guid>(type: "uuid", nullable: false),
                    CustomerType = table.Column<int>(type: "integer", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    ReferenceCurrencyCode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    DailyLimit = table.Column<decimal>(type: "numeric(36,18)", precision: 36, scale: 18, nullable: false),
                    TimeZoneId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    EffectiveFromUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    PublishedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PublishedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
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
                    table.PrimaryKey("PK_ComplianceDailyLimitPolicyVersions", x => x.Id);
                    table.CheckConstraint("CK_DailyLimitPolicyVersions_Amounts", "\"DailyLimit\" >= 0 AND \"Version\" >= 1 AND \"Revision\" >= 1");
                    table.CheckConstraint("CK_DailyLimitPolicyVersions_State", "(\"Status\" = 1 AND \"PublishedAtUtc\" IS NULL AND \"PublishedByUserId\" IS NULL) OR (\"Status\" IN (2, 3) AND \"PublishedAtUtc\" IS NOT NULL AND \"PublishedByUserId\" IS NOT NULL)");
                    table.CheckConstraint("CK_DailyLimitPolicyVersions_Type", "\"CustomerType\" IN (1, 2)");
                    table.CheckConstraint("CK_DailyLimitPolicyVersions_Zone", "length(trim(\"TimeZoneId\")) > 0");
                    table.ForeignKey(
                        name: "FK_ComplianceDailyLimitPolicyVersions_Assets_ReferenceCurrency~",
                        column: x => x.ReferenceCurrencyCode,
                        principalTable: "Assets",
                        principalColumn: "Code",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ComplianceDailyLimitPolicyVersions_ComplianceJurisdictions_~",
                        column: x => x.JurisdictionId,
                        principalTable: "ComplianceJurisdictions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ComplianceDailyLimitUsages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SubjectType = table.Column<int>(type: "integer", nullable: false),
                    SubjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantBusinessProfileId = table.Column<Guid>(type: "uuid", nullable: true),
                    CustomerType = table.Column<int>(type: "integer", nullable: false),
                    UsageDate = table.Column<DateOnly>(type: "date", nullable: false),
                    WindowStartUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    WindowEndUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    JurisdictionId = table.Column<Guid>(type: "uuid", nullable: false),
                    TimeZoneId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ReferenceCurrencyCode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    OpeningPolicyVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReservedAmount = table.Column<decimal>(type: "numeric(36,18)", precision: 36, scale: 18, nullable: false),
                    ConsumedAmount = table.Column<decimal>(type: "numeric(36,18)", precision: 36, scale: 18, nullable: false),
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
                    table.PrimaryKey("PK_ComplianceDailyLimitUsages", x => x.Id);
                    table.CheckConstraint("CK_DailyLimitUsages_Amounts", "\"ReservedAmount\" >= 0 AND \"ConsumedAmount\" >= 0 AND \"Revision\" >= 1");
                    table.CheckConstraint("CK_DailyLimitUsages_Subject", "(\"SubjectType\" = 1 AND \"TenantBusinessProfileId\" IS NULL AND \"CustomerType\" = 1) OR (\"SubjectType\" = 2 AND \"TenantBusinessProfileId\" IS NOT NULL AND \"TenantBusinessProfileId\" = \"SubjectId\" AND \"CustomerType\" = 2) OR (\"SubjectType\" = 3 AND \"TenantBusinessProfileId\" IS NOT NULL AND \"CustomerType\" IN (1, 2))");
                    table.CheckConstraint("CK_DailyLimitUsages_SubjectId", "\"SubjectId\" <> '00000000-0000-0000-0000-000000000000'::uuid");
                    table.CheckConstraint("CK_DailyLimitUsages_Window", "\"WindowEndUtc\" > \"WindowStartUtc\"");
                    table.CheckConstraint("CK_DailyLimitUsages_Zone", "length(trim(\"TimeZoneId\")) > 0");
                    table.ForeignKey(
                        name: "FK_ComplianceDailyLimitUsages_Assets_ReferenceCurrencyCode",
                        column: x => x.ReferenceCurrencyCode,
                        principalTable: "Assets",
                        principalColumn: "Code",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ComplianceDailyLimitUsages_BusinessProfiles_TenantBusinessP~",
                        column: x => x.TenantBusinessProfileId,
                        principalTable: "BusinessProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ComplianceDailyLimitUsages_ComplianceDailyLimitPolicyVersio~",
                        column: x => x.OpeningPolicyVersionId,
                        principalTable: "ComplianceDailyLimitPolicyVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ComplianceDailyLimitUsages_ComplianceJurisdictions_Jurisdic~",
                        column: x => x.JurisdictionId,
                        principalTable: "ComplianceJurisdictions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ComplianceDailyLimitReservations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UsageId = table.Column<Guid>(type: "uuid", nullable: false),
                    PolicyVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperationType = table.Column<int>(type: "integer", nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptNumber = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    SourceCurrencyCode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    SourcePrincipal = table.Column<decimal>(type: "numeric(36,18)", precision: 36, scale: 18, nullable: false),
                    ReferenceCurrencyCode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ReferenceAmount = table.Column<decimal>(type: "numeric(36,18)", precision: 36, scale: 18, nullable: false),
                    FxRate = table.Column<decimal>(type: "numeric(36,18)", precision: 36, scale: 18, nullable: false),
                    FxRateObservationId = table.Column<Guid>(type: "uuid", nullable: true),
                    FxObservedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FxRateSource = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    AcceptedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    ConsumedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReleasedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReleaseReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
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
                    table.PrimaryKey("PK_ComplianceDailyLimitReservations", x => x.Id);
                    table.CheckConstraint("CK_DailyLimitReservations_Amounts", "\"SourcePrincipal\" > 0 AND \"ReferenceAmount\" > 0 AND \"FxRate\" > 0 AND \"AttemptNumber\" >= 1 AND \"Revision\" >= 1");
                    table.CheckConstraint("CK_DailyLimitReservations_Operation", "\"OperationType\" IN (1, 2, 3, 4) AND \"OperationId\" <> '00000000-0000-0000-0000-000000000000'::uuid");
                    table.CheckConstraint("CK_DailyLimitReservations_RateSource", "length(trim(\"FxRateSource\")) > 0");
                    table.CheckConstraint("CK_DailyLimitReservations_State", "(\"Status\" = 1 AND \"ConsumedAtUtc\" IS NULL AND \"ReleasedAtUtc\" IS NULL AND \"ReleaseReason\" IS NULL) OR (\"Status\" = 2 AND \"ConsumedAtUtc\" IS NOT NULL AND \"ConsumedAtUtc\" >= \"AcceptedAtUtc\" AND \"ReleasedAtUtc\" IS NULL AND \"ReleaseReason\" IS NULL) OR (\"Status\" = 3 AND \"ReleasedAtUtc\" IS NOT NULL AND \"ReleasedAtUtc\" >= \"AcceptedAtUtc\" AND \"ConsumedAtUtc\" IS NULL AND \"ReleaseReason\" IS NOT NULL AND length(trim(\"ReleaseReason\")) > 0)");
                    table.CheckConstraint("CK_DailyLimitReservations_Valuation", "(\"SourceCurrencyCode\" = \"ReferenceCurrencyCode\" AND \"FxRate\" = 1 AND \"ReferenceAmount\" = \"SourcePrincipal\" AND \"FxRateObservationId\" IS NULL AND \"FxObservedAtUtc\" IS NULL) OR (\"SourceCurrencyCode\" <> \"ReferenceCurrencyCode\" AND \"FxRateObservationId\" IS NOT NULL AND \"FxObservedAtUtc\" IS NOT NULL AND \"FxObservedAtUtc\" <= \"AcceptedAtUtc\")");
                    table.ForeignKey(
                        name: "FK_ComplianceDailyLimitReservations_Assets_ReferenceCurrencyCo~",
                        column: x => x.ReferenceCurrencyCode,
                        principalTable: "Assets",
                        principalColumn: "Code",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ComplianceDailyLimitReservations_Assets_SourceCurrencyCode",
                        column: x => x.SourceCurrencyCode,
                        principalTable: "Assets",
                        principalColumn: "Code",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ComplianceDailyLimitReservations_ComplianceDailyLimitPolicy~",
                        column: x => x.PolicyVersionId,
                        principalTable: "ComplianceDailyLimitPolicyVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ComplianceDailyLimitReservations_ComplianceDailyLimitUsages~",
                        column: x => x.UsageId,
                        principalTable: "ComplianceDailyLimitUsages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ComplianceDailyLimitReservations_FxRateObservations_FxRateO~",
                        column: x => x.FxRateObservationId,
                        principalTable: "FxRateObservations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDailyLimitPolicyVersions_ReferenceCurrencyCode",
                table: "ComplianceDailyLimitPolicyVersions",
                column: "ReferenceCurrencyCode");

            migrationBuilder.CreateIndex(
                name: "IX_DailyLimitPolicyVersions_Resolution",
                table: "ComplianceDailyLimitPolicyVersions",
                columns: new[] { "JurisdictionId", "CustomerType", "Status", "EffectiveFromUtc" });

            migrationBuilder.CreateIndex(
                name: "UX_DailyLimitPolicyVersions_LineageVersion",
                table: "ComplianceDailyLimitPolicyVersions",
                columns: new[] { "JurisdictionId", "CustomerType", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_DailyLimitPolicyVersions_PublishedStart",
                table: "ComplianceDailyLimitPolicyVersions",
                columns: new[] { "JurisdictionId", "CustomerType", "EffectiveFromUtc" },
                unique: true,
                filter: "\"PublishedAtUtc\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDailyLimitReservations_FxRateObservationId",
                table: "ComplianceDailyLimitReservations",
                column: "FxRateObservationId");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDailyLimitReservations_PolicyVersionId",
                table: "ComplianceDailyLimitReservations",
                column: "PolicyVersionId");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDailyLimitReservations_ReferenceCurrencyCode",
                table: "ComplianceDailyLimitReservations",
                column: "ReferenceCurrencyCode");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDailyLimitReservations_SourceCurrencyCode",
                table: "ComplianceDailyLimitReservations",
                column: "SourceCurrencyCode");

            migrationBuilder.CreateIndex(
                name: "IX_DailyLimitReservations_UsageStatus",
                table: "ComplianceDailyLimitReservations",
                columns: new[] { "UsageId", "Status" });

            migrationBuilder.CreateIndex(
                name: "UX_DailyLimitReservations_AcceptedOperation",
                table: "ComplianceDailyLimitReservations",
                columns: new[] { "OperationType", "OperationId" },
                unique: true,
                filter: "\"Status\" IN (1, 2)");

            migrationBuilder.CreateIndex(
                name: "UX_DailyLimitReservations_OperationAttempt",
                table: "ComplianceDailyLimitReservations",
                columns: new[] { "OperationType", "OperationId", "AttemptNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDailyLimitUsages_JurisdictionId",
                table: "ComplianceDailyLimitUsages",
                column: "JurisdictionId");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDailyLimitUsages_OpeningPolicyVersionId",
                table: "ComplianceDailyLimitUsages",
                column: "OpeningPolicyVersionId");

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceDailyLimitUsages_ReferenceCurrencyCode",
                table: "ComplianceDailyLimitUsages",
                column: "ReferenceCurrencyCode");

            migrationBuilder.CreateIndex(
                name: "IX_DailyLimitUsages_TenantDate",
                table: "ComplianceDailyLimitUsages",
                columns: new[] { "TenantBusinessProfileId", "UsageDate" });

            migrationBuilder.CreateIndex(
                name: "UX_DailyLimitUsages_SubjectDate",
                table: "ComplianceDailyLimitUsages",
                columns: new[] { "SubjectType", "SubjectId", "UsageDate" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceJurisdictions_Code",
                table: "ComplianceJurisdictions",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ComplianceJurisdictions_CountryCode_IsActive",
                table: "ComplianceJurisdictions",
                columns: new[] { "CountryCode", "IsActive" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ComplianceDailyLimitReservations");

            migrationBuilder.DropTable(
                name: "ComplianceDailyLimitUsages");

            migrationBuilder.DropTable(
                name: "ComplianceDailyLimitPolicyVersions");

            migrationBuilder.DropTable(
                name: "ComplianceJurisdictions");
        }
    }
}
