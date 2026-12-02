using KorridorX.Dtos.Compliance;

namespace KorridorX.Services.Compliance;

public interface IBusinessOwnerSignaService
{
    Task<BusinessOwnerSignaStatusDto> RequestAsync(Guid userId, Guid applicationId, Guid ownerId, CancellationToken ct = default);
    Task<BusinessOwnerSignaStatusDto> GetStatusAsync(Guid userId, Guid applicationId, Guid ownerId, CancellationToken ct = default);
    Task<BusinessOwnerSignaStatusDto> RefreshAsync(Guid userId, Guid applicationId, Guid ownerId, CancellationToken ct = default);
    Task<BusinessOwnerSignaLaunchDto> LaunchAsync(Guid userId, Guid applicationId, Guid ownerId, CancellationToken ct = default);
    Task<BusinessOwnerSignaStatusDto> GetAdminStatusAsync(Guid actorId, Guid applicationId, Guid ownerId, Guid attemptId, CancellationToken ct = default);
    Task<BusinessOwnerSignaHandoffDto> PrepareHandoffAsync(Guid actorId, Guid applicationId, Guid ownerId, Guid attemptId, string reason, CancellationToken ct = default);
    Task<BusinessOwnerSignaStatusDto> RecordHandoffAsync(Guid actorId, Guid applicationId, Guid ownerId, Guid attemptId, string reason, string externalReference, long expectedRevision, CancellationToken ct = default);
    Task<BusinessOwnerSignaStatusDto> BindSessionAsync(Guid actorId, Guid applicationId, Guid ownerId, Guid attemptId, string providerSessionId, string reason, long expectedRevision, CancellationToken ct = default);
    Task<BusinessOwnerSignaStatusDto> RefreshAdminAsync(Guid actorId, Guid applicationId, Guid ownerId, Guid attemptId, CancellationToken ct = default);
    Task<BusinessOwnerSignaStatusDto> SupersedeAsync(Guid actorId, Guid applicationId, Guid ownerId, Guid attemptId, string reason, long expectedRevision, CancellationToken ct = default);
    Task ReconcileAttemptAsync(Guid attemptId, CancellationToken ct = default);
}
