namespace KorridorX.Providers.Remittance.Blaaiz;

public interface IBlaaizTokenService
{
    Task<string> GetAccessTokenAsync(CancellationToken ct = default);

    // Signa requires explicit opt-in scopes. Never fall back to the general payment token.
    Task<string> GetSignaReadAccessTokenAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("This token service does not support Signa reads.");
    Task<string> GetSignaCreateAccessTokenAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("This token service does not support Signa session creation.");
    Task<string> GetSignaCancelAccessTokenAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("This token service does not support Signa cancellation.");
    Task<string> GetSignaPiiReadAccessTokenAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("This token service does not support Signa evidence reads.");
    Task<string> GetSignaCustomerAssociationAccessTokenAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("This token service does not support Signa customer association.");
    Task<string> GetSignaCustomerReadAccessTokenAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("This token service does not support Signa customer reads.");


    // A custom implementation must opt in to the scoped read path; never silently use a broader token.
    Task<string> GetInteracAutoDepositReadAccessTokenAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("This Blaaiz token service does not support Interac registration reads.");

    // Fee quotation needs fees:read, isolated from the production payout token.
    Task<string> GetFeeReadAccessTokenAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("This Blaaiz token service does not support fee reads.");
}
