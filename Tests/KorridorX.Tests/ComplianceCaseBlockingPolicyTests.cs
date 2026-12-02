using KorridorX.Models.Compliance;
using KorridorX.Models.Enums;
using KorridorX.Services.Compliance;

namespace KorridorX.Tests;

public sealed class ComplianceCaseBlockingPolicyTests
{
    [Theory]
    [InlineData(ComplianceCaseStatus.Open, null, true)]
    [InlineData(ComplianceCaseStatus.InReview, null, true)]
    [InlineData(ComplianceCaseStatus.AwaitingInformation, null, true)]
    [InlineData(ComplianceCaseStatus.Resolved, null, false)]
    [InlineData(ComplianceCaseStatus.Resolved, ComplianceCaseDecision.FalsePositive, false)]
    [InlineData(ComplianceCaseStatus.Resolved, ComplianceCaseDecision.ConfirmedMatch, true)]
    [InlineData(ComplianceCaseStatus.Resolved, ComplianceCaseDecision.ReportFiled, true)]
    [InlineData(ComplianceCaseStatus.Closed, ComplianceCaseDecision.ConfirmedMatch, false)]
    [InlineData(ComplianceCaseStatus.Closed, ComplianceCaseDecision.ReportFiled, false)]
    public void BlockingCases_PreservesCaseDecisionSemantics(ComplianceCaseStatus status,
        ComplianceCaseDecision? decision, bool expected)
    {
        var rule = ComplianceCaseBlockingPolicy.BlockingCases.Compile();
        var subject = new ComplianceCase { Status = status, Decision = decision, IsBlocking = true };
        Assert.Equal(expected, rule(subject));
        subject.IsBlocking = false;
        Assert.False(rule(subject));
        subject.IsBlocking = true;
        subject.IsDeleted = true;
        Assert.False(rule(subject));
    }
}
