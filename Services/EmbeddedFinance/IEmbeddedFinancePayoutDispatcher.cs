namespace KorridorX.Services.EmbeddedFinance;

// Application/worker coordination only; there is no customer dispatch endpoint.
public interface IEmbeddedFinancePayoutDispatcher
{
    Task<int> DispatchPendingAsync(int batchSize, CancellationToken ct = default);
    Task<bool> DispatchAsync(Guid payoutId, CancellationToken ct = default);
}
