using System.Globalization;
using KorridorX.Services.Compliance;
using KorridorX.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;
namespace KorridorX.Tests;
public sealed class AdminDailyLimitRulesTests
{
 [Theory]
 [InlineData("0", "0")]
 [InlineData("100.00", "100")]
 [InlineData(" 100.00 ", "100")]
 [InlineData("9007199254740993.01", "9007199254740993.01")]
 [InlineData("0.000000000000000001", "0.000000000000000001")]
 [InlineData("999999999999999999", "999999999999999999")]
 public void Amount_preserves_exact_invariant_decimal(string input,string expected) => Assert.Equal(expected,AdminDailyLimitRules.Money(AdminDailyLimitRules.Amount(input)));
 [Theory]
 [InlineData("1e3")][InlineData("1,000")][InlineData("-1")][InlineData("NaN")][InlineData("+1")][InlineData("01")][InlineData(".5")][InlineData("1.")][InlineData("0.0000000000000000001")][InlineData("999999999999999999.123456789012345678")]
 public void Amount_rejects_ambiguous_or_silently_rounded_values(string value) => Assert.Throws<InvalidOperationException>(()=>AdminDailyLimitRules.Amount(value));
 [Fact]
 public void Server_midnight_ignores_device_timezone() => Assert.Equal(new DateTime(2026,12,1,23,0,0,DateTimeKind.Utc),AdminDailyLimitRules.Midnight(new(2026,12,2),"Africa/Lagos"));
 [Theory][InlineData("2026-03-08",23)][InlineData("2026-11-01",25)]
 public void Jurisdiction_day_observes_dst(string date,int hours)
 {var day=DateOnly.ParseExact(date,"yyyy-MM-dd",CultureInfo.InvariantCulture);Assert.Equal(hours,(AdminDailyLimitRules.Midnight(day.AddDays(1),"America/Toronto")-AdminDailyLimitRules.Midnight(day,"America/Toronto")).TotalHours);}
 [Theory][InlineData("Device/Local")][InlineData("GMT+1")]
 public void Unknown_server_timezone_is_rejected(string zone)=>Assert.Throws<InvalidOperationException>(()=>AdminDailyLimitRules.Midnight(new(2026,12,2),zone));
 [Fact] public void Skipped_jurisdiction_date_is_rejected()=>Assert.Throws<InvalidOperationException>(()=>AdminDailyLimitRules.Midnight(new(2011,12,30),"Pacific/Apia"));
 [Theory][InlineData(0,1)][InlineData(1,2)][InlineData(-1,1)]
 public void Stale_revision_is_rejected(long expected,long actual)=>Assert.Throws<DbUpdateConcurrencyException>(()=>AdminDailyLimitRules.Revision(expected,actual));
 [Fact] public void Current_revision_is_accepted()=>AdminDailyLimitRules.Revision(3,3);
 [Theory][InlineData(0)][InlineData(4)] public void Invalid_subject_type_is_rejected(int type)=>Assert.Throws<InvalidOperationException>(()=>AdminDailyLimitRules.Subject((ComplianceDailyLimitSubjectType)type,Guid.NewGuid()));
 [Fact] public void Empty_subject_is_rejected()=>Assert.Throws<InvalidOperationException>(()=>AdminDailyLimitRules.Subject(ComplianceDailyLimitSubjectType.CustomerProfile,Guid.Empty));
 [Theory][InlineData(0)][InlineData(3)] public void Invalid_customer_classification_is_rejected(int type)=>Assert.Throws<InvalidOperationException>(()=>AdminDailyLimitRules.CustomerType((CustomerType)type));
 [Theory][InlineData(1)][InlineData(2)] public void Supported_customer_classification_is_accepted(int type)=>AdminDailyLimitRules.CustomerType((CustomerType)type);
 [Theory][InlineData("")][InlineData(" \t")][InlineData("case\nsecret")][InlineData("123456")]
 public void Audit_text_requires_bounded_printable_content(string value)=>Assert.Throws<InvalidOperationException>(()=>AdminDailyLimitRules.Text(value,5,"Reason"));
 [Fact] public void Audit_text_is_trimmed()=>Assert.Equal("case",AdminDailyLimitRules.Text(" case ",5,"Reason"));
}
