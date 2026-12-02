using System.Reflection;
using KorridorX.Controllers;
using KorridorX.Dtos.Compliance;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xunit;
namespace KorridorX.Tests;
public sealed class CustomerDailyBudgetBoundaryTests
{
 [Fact] public void Both_budget_reads_require_authentication_and_disable_caching()
 {var type=typeof(CustomerDailyBudgetController);Assert.NotNull(type.GetCustomAttribute<AuthorizeAttribute>());Assert.True(type.GetCustomAttribute<ResponseCacheAttribute>()!.NoStore);Assert.Empty(type.GetMethods().SelectMany(x=>x.GetCustomAttributes<AllowAnonymousAttribute>()));}
 [Fact] public void Customers_cannot_choose_another_subject_or_actor_in_read_parameters()
 {foreach(var name in new[]{"Personal","Business"}){var method=typeof(CustomerDailyBudgetController).GetMethod(name)!;Assert.NotNull(method.GetCustomAttribute<HttpGetAttribute>());Assert.All(method.GetParameters(),x=>Assert.Equal(typeof(CancellationToken),x.ParameterType));}}
 [Fact] public void Company_budget_uses_existing_business_portal_roles()
 {Assert.Equal("Business,BusinessAdmin",typeof(CustomerDailyBudgetController).GetMethod("Business")!.GetCustomAttribute<AuthorizeAttribute>()!.Roles);}
 [Fact] public void Customer_budget_boundary_preserves_decimal_strings_and_hides_internal_subjects()
 {var t=typeof(CustomerDailyBudgetDto);foreach(var name in new[]{"DailyLimit","ConsumedAmount","ReservedAmount","RemainingAmount"})Assert.Equal(typeof(string),t.GetProperty(name)!.PropertyType);foreach(var name in new[]{"SubjectId","UserId","TenantBusinessProfileId","EvidenceReference","ProviderCustomerId"})Assert.Null(t.GetProperty(name));}
}
