using System.Reflection;
using KorridorX.Controllers;
using KorridorX.Dtos.Compliance;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xunit;
namespace KorridorX.Tests;
public sealed class AdminDailyLimitBoundaryTests
{
 [Fact] public void Controller_limits_every_action_to_existing_compliance_roles()
 {var t=typeof(AdminDailyLimitsController);Assert.Equal("Admin,SuperAdmin,Compliance",t.GetCustomAttribute<AuthorizeAttribute>()!.Roles);Assert.Empty(t.GetMethods().SelectMany(x=>x.GetCustomAttributes<AllowAnonymousAttribute>()));}
 [Fact] public void Responses_are_not_cacheable()=>Assert.True(typeof(AdminDailyLimitsController).GetCustomAttribute<ResponseCacheAttribute>()!.NoStore);
 [Fact] public void Monetary_fields_are_strings_at_the_browser_boundary()
 {Assert.Equal(typeof(string),typeof(SaveDailyPolicyRequest).GetProperty("DailyLimit")!.PropertyType);foreach(var name in new[]{"DailyLimit","ReservedAmount","ConsumedAmount","RemainingAmount"})Assert.Equal(typeof(string),typeof(AdminDailyUsageDto).GetProperty(name)!.PropertyType);}
 [Fact] public void Assignment_request_cannot_choose_tenant_or_operator_identity()
 {var names=typeof(SaveDailyAssignmentRequest).GetProperties().Select(x=>x.Name).ToArray();Assert.DoesNotContain("TenantBusinessProfileId",names);Assert.DoesNotContain("AssignedByUserId",names);Assert.DoesNotContain("ActorId",names);}
 [Fact] public void Verification_list_excludes_restricted_provider_evidence_and_launch_links()
 {var names=typeof(AdminVerificationProgressDto).GetProperties().Select(x=>x.Name).ToArray();foreach(var field in new[]{"ProviderSessionId","ProviderCustomerId","VerificationLink","FullDocumentHash","AmlMatchTypesJson","DateOfBirth","Email"})Assert.DoesNotContain(field,names);}
 [Fact] public void Review_resolution_cannot_submit_usage_amount_or_provider_verdict()
 {var names=typeof(ResolveDailyReviewRequest).GetProperties().Select(x=>x.Name).ToArray();Assert.Equal(4,names.Length);Assert.DoesNotContain("ConsumedAmount",names);Assert.DoesNotContain("ProviderStatus",names);Assert.DoesNotContain("Status",names);}
}
