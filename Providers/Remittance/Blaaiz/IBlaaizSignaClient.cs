using KorridorX.Providers.Remittance.Blaaiz.Models;

namespace KorridorX.Providers.Remittance.Blaaiz;

public interface IBlaaizSignaClient
{
    BlaaizSignaConnection CaptureConnection();
    string GetConnectionFingerprint();
    Task<BlaaizSignaSession> CreateSessionAsync(string storedExactRequestJson, CancellationToken ct = default);
    Task<BlaaizSignaSession> GetSessionAsync(string sessionId, CancellationToken ct = default);
    Task<BlaaizSignaLink> IssueVerificationLinkAsync(string sessionId, CancellationToken ct = default);
    Task<BlaaizSignaSession> CancelSessionAsync(string sessionId, CancellationToken ct = default);
    Task<BlaaizSignaApplicantData> GetApplicantDataAsync(string sessionId, CancellationToken ct = default);
    Task<BlaaizSignaCustomer> AssociateCustomerAsync(string customerId, string sessionId, CancellationToken ct = default);
    Task<BlaaizSignaCustomer> GetCustomerAsync(string customerId, CancellationToken ct = default);
}
