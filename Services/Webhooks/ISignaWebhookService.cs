namespace KorridorX.Services.Webhooks;

public interface ISignaWebhookService
{
    Task<BlaaizWebhookResult> EnqueueAsync(
        byte[] rawPayload,
        string? signature,
        string? timestamp,
        CancellationToken ct = default);

    Task<int> ProcessPendingAsync(int batchSize, CancellationToken ct = default);
}
