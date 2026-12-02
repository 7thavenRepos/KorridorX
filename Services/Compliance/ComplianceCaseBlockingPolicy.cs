using System.Linq.Expressions;
using KorridorX.Models.Compliance;
using KorridorX.Models.Enums;

namespace KorridorX.Services.Compliance;

public static class ComplianceCaseBlockingPolicy
{
    // A resolved confirmed match/report remains blocking until the case is closed.
    public static Expression<Func<ComplianceCase, bool>> BlockingCases => x =>
        !x.IsDeleted && x.IsBlocking && x.Status != ComplianceCaseStatus.Closed &&
        (x.Status != ComplianceCaseStatus.Resolved ||
         x.Decision == ComplianceCaseDecision.ConfirmedMatch ||
         x.Decision == ComplianceCaseDecision.ReportFiled);
}
