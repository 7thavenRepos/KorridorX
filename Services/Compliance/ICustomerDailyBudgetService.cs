using KorridorX.Dtos.Compliance;
namespace KorridorX.Services.Compliance;
public interface ICustomerDailyBudgetService
{
    Task<CustomerDailyBudgetDto> GetPersonalAsync(Guid userId, CancellationToken ct = default);
    Task<CustomerDailyBudgetDto> GetBusinessAsync(Guid userId, CancellationToken ct = default);
}
