using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace KorridorX.Data.Configurations;

public sealed class ComplianceDailyLimitExclusionConfiguration : IEntityTypeConfiguration<ComplianceDailyLimitExclusion>
{
    public void Configure(EntityTypeBuilder<ComplianceDailyLimitExclusion> b)
    {
        b.ToTable("ComplianceDailyLimitExclusions", t =>
        {
            t.HasCheckConstraint("CK_DailyLimitExclusions_Subject", "\"SubjectId\" <> '00000000-0000-0000-0000-000000000000'::uuid AND ((\"SubjectType\" = 1 AND \"TenantBusinessProfileId\" IS NULL) OR (\"SubjectType\" = 2 AND \"TenantBusinessProfileId\" IS NOT NULL AND \"TenantBusinessProfileId\" = \"SubjectId\") OR (\"SubjectType\" = 3 AND \"TenantBusinessProfileId\" IS NOT NULL AND \"TenantBusinessProfileId\" <> '00000000-0000-0000-0000-000000000000'::uuid))");
            t.HasCheckConstraint("CK_DailyLimitExclusions_Revision", "\"Revision\" >= 1");
            t.HasCheckConstraint("CK_DailyLimitExclusions_Actor", "NOT \"IsActive\" OR (\"CreatedByUserId\" IS NOT NULL AND \"CreatedByUserId\" <> '00000000-0000-0000-0000-000000000000'::uuid)");
        });
        b.HasIndex(x => new { x.SubjectType, x.SubjectId }).IsUnique()
            .HasDatabaseName("UX_DailyLimitExclusions_Subject");
        b.HasIndex(x => new { x.IsActive, x.CreatedAt });
        b.HasOne<BusinessProfile>().WithMany().HasForeignKey(x => x.TenantBusinessProfileId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.IsActive).HasDefaultValue(false);
        b.Property(x => x.Revision).HasDefaultValue(1L).IsConcurrencyToken();
        foreach (var name in new[] { nameof(ComplianceDailyLimitExclusion.SubjectType), nameof(ComplianceDailyLimitExclusion.SubjectId), nameof(ComplianceDailyLimitExclusion.TenantBusinessProfileId) })
            b.Property(name).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
    }
}
