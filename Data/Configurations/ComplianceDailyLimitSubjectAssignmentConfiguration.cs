using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace KorridorX.Data.Configurations;

public sealed class ComplianceDailyLimitSubjectAssignmentConfiguration : IEntityTypeConfiguration<ComplianceDailyLimitSubjectAssignment>
{
    public void Configure(EntityTypeBuilder<ComplianceDailyLimitSubjectAssignment> b)
    {
        b.ToTable("ComplianceDailyLimitSubjectAssignments", t =>
        {
            t.HasCheckConstraint("CK_DailyLimitAssignments_SubjectId", "\"SubjectId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"Revision\" >= 1");
            t.HasCheckConstraint("CK_DailyLimitAssignments_Subject", "(\"SubjectType\" = 1 AND \"TenantBusinessProfileId\" IS NULL AND \"CustomerType\" = 1) OR (\"SubjectType\" = 2 AND \"TenantBusinessProfileId\" = \"SubjectId\" AND \"TenantBusinessProfileId\" IS NOT NULL AND \"CustomerType\" = 2) OR (\"SubjectType\" = 3 AND \"TenantBusinessProfileId\" IS NOT NULL AND \"CustomerType\" IN (1, 2))");
            t.HasCheckConstraint("CK_DailyLimitAssignments_Review", "NOT \"IsActive\" OR (\"AssignedByUserId\" IS NOT NULL AND \"AssignedByUserId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND \"AssignedAtUtc\" IS NOT NULL AND \"AssignmentReason\" IS NOT NULL AND length(trim(\"AssignmentReason\")) > 0 AND \"EvidenceReference\" IS NOT NULL AND length(trim(\"EvidenceReference\")) > 0)");
        });
        b.HasIndex(x => new { x.SubjectType, x.SubjectId }).IsUnique()
            .HasDatabaseName("UX_DailyLimitAssignments_Subject");
        b.HasOne<BusinessProfile>().WithMany().HasForeignKey(x => x.TenantBusinessProfileId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ComplianceJurisdiction>().WithMany().HasForeignKey(x => x.JurisdictionId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.IsActive).HasDefaultValue(false);
        b.Property(x => x.AssignmentReason).HasMaxLength(1000);
        b.Property(x => x.EvidenceReference).HasMaxLength(200);
        b.Property(x => x.Revision).HasDefaultValue(1L).IsConcurrencyToken();
        foreach (var name in new[] { nameof(ComplianceDailyLimitSubjectAssignment.SubjectType), nameof(ComplianceDailyLimitSubjectAssignment.SubjectId), nameof(ComplianceDailyLimitSubjectAssignment.TenantBusinessProfileId) })
            b.Property(name).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
    }
}
