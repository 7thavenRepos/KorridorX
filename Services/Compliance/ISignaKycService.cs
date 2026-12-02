using KorridorX.Dtos.Compliance;

namespace KorridorX.Services.Compliance;

public interface ISignaKycService
{
    Task<SignaKycStatusDto> StartOrResumeAsync(Guid userId, Guid applicationId, CancellationToken ct = default);
    Task<SignaKycStatusDto> GetStatusAsync(Guid userId, Guid applicationId, CancellationToken ct = default);
    Task<SignaKycStatusDto> RefreshAsync(Guid userId, Guid applicationId, CancellationToken ct = default);
    Task<SignaKycLaunchDto> LaunchAsync(Guid userId, Guid applicationId, CancellationToken ct = default);
    Task<SignaKycStatusDto> CancelAsync(Guid userId, Guid applicationId, CancellationToken ct = default);

    // Worker/webhook processing resolves a persisted local attempt; never an arbitrary browser session ID.
    Task ReconcileAttemptAsync(Guid attemptId, CancellationToken ct = default);
}
