using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using KorridorX.Exceptions;
using KorridorX.Models.Enums;
using KorridorX.Providers.Remittance.Blaaiz.Models;
using KorridorX.Services.Providers;

namespace KorridorX.Providers.Remittance.Blaaiz;

public class BlaaizApiClient : IBlaaizApiClient
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new BlaaizStringOrNumberJsonConverter()
        }
    };

    private sealed class BlaaizStringOrNumberJsonConverter : JsonConverter<string>
    {
        public override string? Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return reader.GetString();
            }

            if (reader.TokenType == JsonTokenType.Number)
            {
                using var document = JsonDocument.ParseValue(ref reader);
                return document.RootElement.GetRawText();
            }

            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            throw new JsonException(
                $"Expected a JSON string or number but found {reader.TokenType}.");
        }

        public override void Write(
            Utf8JsonWriter writer,
            string value,
            JsonSerializerOptions options)
        {
            writer.WriteStringValue(value);
        }
    }

    private readonly HttpClient _httpClient;
    private readonly IBlaaizTokenService _tokenService;
    private readonly IProviderRequestAuditService _auditService;

    public BlaaizApiClient(
        HttpClient httpClient,
        IBlaaizTokenService tokenService,
        IProviderRequestAuditService auditService)
    {
        _httpClient = httpClient;
        _tokenService = tokenService;
        _auditService = auditService;
    }

    // POST is a quote-only provider operation: no payout, debit or reservation.
    public Task<BlaaizApiResult<BlaaizFeeBreakdownResponse>> GetFeeBreakdownAsync(
        BlaaizFeeBreakdownRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.FromCurrencyId) ||
            !string.Equals(request.FromCurrencyId, request.ToCurrencyId, StringComparison.Ordinal) ||
            request.FromAmount <= 0m || string.IsNullOrWhiteSpace(request.CustomerId))
            throw new InvalidOperationException("A same-currency fee quote requires the source currency, positive amount and verified provider customer.");

        return SendAsync<BlaaizFeeBreakdownRequest, BlaaizFeeBreakdownResponse>(
            HttpMethod.Post,
            "/api/external/fees/breakdown",
            request,
            JsonSerializer.Serialize(request, SerializerOptions),
            null, null, null, null, ct, useFeeReadToken: true);
    }

    public Task<BlaaizApiResult<BlaaizCryptoWalletListResponse>> ListCryptoWalletsAsync(
        CancellationToken ct = default)
    {
        return SendAsync<object, BlaaizCryptoWalletListResponse>(
            HttpMethod.Get,
            "/api/external/crypto/wallets",
            null,
            null,
            null,
            null,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizCryptoPayoutResponse>> InitiateCryptoPayoutAsync(
        BlaaizCryptoPayoutRequest request,
        string idempotencyKey,
        Guid payoutId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new InvalidOperationException("Blaaiz crypto payout idempotency key is required.");

        var cleanKey = idempotencyKey.Trim();
        if (cleanKey.Length > 255)
            throw new InvalidOperationException("Blaaiz crypto payout idempotency key cannot exceed 255 characters.");

        var auditBody = JsonSerializer.Serialize(new
        {
            customer_id = request.CustomerId,
            wallet_id = request.WalletId,
            amount = request.Amount,
            address = MaskSensitive(request.Address),
            network = request.Network,
            token = request.Token
        }, SerializerOptions);

        return SendAsync<BlaaizCryptoPayoutRequest, BlaaizCryptoPayoutResponse>(
            HttpMethod.Post,
            "/api/external/crypto/payouts",
            request,
            auditBody,
            null,
            null,
            payoutId,
            null,
            ct,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Idempotency-Key"] = cleanKey
            });
    }

    public Task<BlaaizApiResult<BlaaizCryptoCollectionResponse>> InitiateCryptoCollectionAsync(
        BlaaizCryptoCollectionRequest request,
        Guid depositIntentId,
        CancellationToken ct = default)
    {
        var auditBody = JsonSerializer.Serialize(new
        {
            depositIntentId,
            amount = request.Amount,
            wallet_id = request.WalletId,
            network = request.Network,
            token = request.Token,
            customer_id = request.CustomerId
        }, SerializerOptions);

        return SendAsync<BlaaizCryptoCollectionRequest, BlaaizCryptoCollectionResponse>(
            HttpMethod.Post,
            "/api/external/collection/crypto",
            request,
            auditBody,
            null,
            null,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<List<BlaaizWalletData>>> ListWalletsAsync(
        CancellationToken ct = default)
    {
        return SendAsync<object, List<BlaaizWalletData>>(
            HttpMethod.Get,
            "/api/external/wallet",
            null,
            null,
            null,
            null,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizWalletData>> GetWalletAsync(
        string providerWalletId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerWalletId))
            throw new InvalidOperationException("Provider wallet ID is required.");

        var endpoint = $"/api/external/wallet/{Uri.EscapeDataString(providerWalletId.Trim())}";
        return SendAsync<object, BlaaizWalletData>(
            HttpMethod.Get,
            endpoint,
            null,
            JsonSerializer.Serialize(new { providerWalletId }),
            null,
            null,
            null,
            null,
            ct);
    }

    // Registration/activation is performed in the provider dashboard. These methods only read it.
    public Task<BlaaizApiResult<BlaaizInteracAutoDepositEmailEnvelope>> GetInteracAutoDepositEmailAsync(
        string registrationId,
        CancellationToken ct = default)
    {
        if (!Guid.TryParse(registrationId?.Trim(), out var parsedId) || parsedId == Guid.Empty)
            throw new InvalidOperationException("A valid provider Interac registration ID is required.");

        var providerRegistrationId = parsedId.ToString("D");
        return SendAsync<object, BlaaizInteracAutoDepositEmailEnvelope>(
            HttpMethod.Get,
            $"/api/external/interac-auto-deposit-email/{providerRegistrationId}",
            null,
            JsonSerializer.Serialize(new { providerRegistrationId }),
            null,
            null,
            null,
            null,
            ct,
            useInteracRegistrationReadToken: true);
    }

    public Task<BlaaizApiResult<BlaaizInteracAutoDepositEmailListEnvelope>> ListInteracAutoDepositEmailsAsync(
        string? status = null,
        string? searchTerm = null,
        int page = 1,
        CancellationToken ct = default)
    {
        var cleanStatus = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToUpperInvariant();
        if (cleanStatus is not null and not ("PENDING" or "PROCESSING" or "ACTIVE" or "BLOCKED"))
            throw new InvalidOperationException("The provider Interac registration status filter is invalid.");
        if (page < 1)
            throw new InvalidOperationException("The provider Interac registration page must be at least one.");
        var cleanSearchTerm = string.IsNullOrWhiteSpace(searchTerm) ? null : searchTerm.Trim();
        if (cleanSearchTerm?.Length > 255)
            throw new InvalidOperationException("The provider Interac email search text cannot exceed 255 characters.");

        var query = new List<string> { $"page={page}" };
        if (cleanStatus is not null)
            query.Add($"status={Uri.EscapeDataString(cleanStatus)}");
        if (cleanSearchTerm is not null)
            query.Add($"search_term={Uri.EscapeDataString(cleanSearchTerm)}");

        return SendAsync<object, BlaaizInteracAutoDepositEmailListEnvelope>(
            HttpMethod.Get,
            "/api/external/interac-auto-deposit-email?" + string.Join("&", query),
            null,
            JsonSerializer.Serialize(new { status = cleanStatus, searchTerm = cleanSearchTerm, page }),
            null,
            null,
            null,
            null,
            ct,
            useInteracRegistrationReadToken: true);
    }

    public Task<BlaaizApiResult<BlaaizSwapResponse>> SwapBusinessWalletsAsync(
        BlaaizSwapRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.FromBusinessWalletId) ||
            string.IsNullOrWhiteSpace(request.ToBusinessWalletId))
            throw new InvalidOperationException("Both provider wallet IDs are required for a swap.");

        return SendAsync<BlaaizSwapRequest, BlaaizSwapResponse>(
            HttpMethod.Post,
            "/api/external/swap",
            request,
            JsonSerializer.Serialize(request, SerializerOptions),
            null,
            null,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<List<BlaaizBankData>>> ListBanksAsync(
        string? countryCode = null,
        string? currencyCode = null,
        CancellationToken ct = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(countryCode))
        {
            query.Add($"country={Uri.EscapeDataString(countryCode.Trim().ToUpperInvariant())}");
        }

        if (!string.IsNullOrWhiteSpace(currencyCode))
        {
            query.Add($"currency={Uri.EscapeDataString(currencyCode.Trim().ToUpperInvariant())}");
        }

        var endpoint = "/api/external/bank" + (query.Count == 0 ? "" : $"?{string.Join("&", query)}");

        return SendAsync<object, List<BlaaizBankData>>(
            HttpMethod.Get,
            endpoint,
            null,
            JsonSerializer.Serialize(new { countryCode, currencyCode }),
            null,
            null,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizResolveBankAccountResponse>> ResolveBankAccountAsync(
        BlaaizResolveBankAccountRequest request,
        CancellationToken ct = default)
    {
        var auditBody = JsonSerializer.Serialize(new
        {
            account_number = MaskSensitive(request.AccountNumber),
            bank_id = request.BankId
        });

        return SendAsync<BlaaizResolveBankAccountRequest, BlaaizResolveBankAccountResponse>(
            HttpMethod.Post,
            "/api/external/bank/account-lookup",
            request,
            auditBody,
            null,
            null,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizWebhookReplayResponse>> ReplayWebhookAsync(
        BlaaizWebhookReplayRequest request,
        CancellationToken ct = default)
    {
        return SendAsync<BlaaizWebhookReplayRequest, BlaaizWebhookReplayResponse>(
            HttpMethod.Post,
            "/api/external/webhook-replay",
            request,
            JsonSerializer.Serialize(request, SerializerOptions),
            null,
            null,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizRefundEnvelope>> InitiateRefundAsync(
        BlaaizRefundRequest request,
        Guid? transferId = null,
        Guid? collectionId = null,
        CancellationToken ct = default)
    {
        return SendAsync<BlaaizRefundRequest, BlaaizRefundEnvelope>(
            HttpMethod.Post,
            "/api/external/refund",
            request,
            JsonSerializer.Serialize(request, SerializerOptions),
            transferId,
            collectionId,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizRefundEnvelope>> GetRefundAsync(
        string providerRefundId,
        Guid? transferId = null,
        Guid? collectionId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerRefundId))
        {
            throw new InvalidOperationException("Provider refund ID is required.");
        }

        var endpoint = $"/api/external/refund/{Uri.EscapeDataString(providerRefundId.Trim())}";

        return SendAsync<object, BlaaizRefundEnvelope>(
            HttpMethod.Get,
            endpoint,
            null,
            JsonSerializer.Serialize(new { providerRefundId }),
            transferId,
            collectionId,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizCustomerEnvelope>> CreateCustomerAsync(
        BlaaizCreateCustomerRequest request,
        Guid customerProfileId,
        CancellationToken ct = default)
    {
        // Individual bootstrap may use verified Signa applicant facts. They belong on the
        // provider wire, never in ordinary request logs or provider-error diagnostics.
        var auditBody = JsonSerializer.Serialize(new
        {
            customerProfileId,
            type = request.Type == "individual" ? "individual" : "other",
            country = request.Country is { Length: 2 } && request.Country.All(char.IsAsciiLetter)
                ? request.Country.ToUpperInvariant() : null,
            id_type = request.IdType is "passport" or "drivers_license" or "resident_permit" ? request.IdType : null,
            has_identity_number = !string.IsNullOrWhiteSpace(request.IdNumber),
            has_name = !string.IsNullOrWhiteSpace(request.FirstName) || !string.IsNullOrWhiteSpace(request.LastName),
            has_contact = !string.IsNullOrWhiteSpace(request.Email) || !string.IsNullOrWhiteSpace(request.Phone),
            has_birth_date = !string.IsNullOrWhiteSpace(request.DateOfBirth),
            has_address = !string.IsNullOrWhiteSpace(request.Street) || !string.IsNullOrWhiteSpace(request.City),
            has_document_dates = !string.IsNullOrWhiteSpace(request.IdIssueDate) || !string.IsNullOrWhiteSpace(request.IdExpiryDate)
        });

        return SendAsync<BlaaizCreateCustomerRequest, BlaaizCustomerEnvelope>(
            HttpMethod.Post,
            "/api/external/customer",
            request,
            auditBody,
            null,
            null,
            null,
            RedactIndividualCustomerResponse,
            ct,
            suppressIndividualCustomerDetails: true);
    }

    public Task<BlaaizApiResult<BlaaizCustomerEnvelope>> GetCustomerAsync(
        string providerCustomerId,
        Guid customerProfileId,
        CancellationToken ct = default)
    {
        var endpoint = $"/api/external/customer/{Uri.EscapeDataString(providerCustomerId)}";

        return SendAsync<object, BlaaizCustomerEnvelope>(
            HttpMethod.Get,
            endpoint,
            null,
            JsonSerializer.Serialize(new { customerProfileId, providerCustomerId }),
            null,
            null,
            null,
            RedactIndividualCustomerResponse,
            ct,
            suppressIndividualCustomerDetails: true);
    }

    public Task<BlaaizApiResult<BlaaizIdentificationTypeEnvelope>> GetIndividualIdentificationTypeAsync(
        string providerCustomerId,
        Guid customerProfileId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerCustomerId))
            throw new InvalidOperationException("A verified individual provider customer is required.");
        var endpoint = "/api/external/virtual-bank-account/identification-type?customer_id=" +
            Uri.EscapeDataString(providerCustomerId.Trim());
        return SendAsync<object, BlaaizIdentificationTypeEnvelope>(
            HttpMethod.Get,
            endpoint,
            null,
            JsonSerializer.Serialize(new { customerProfileId, providerCustomerId }),
            null, null, null, null, ct);
    }

    public Task<BlaaizApiResult<BlaaizCustomerEnvelope>> UpdateIndividualCustomerTinAsync(
        string providerCustomerId,
        string tin,
        Guid customerProfileId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerCustomerId) || string.IsNullOrWhiteSpace(tin))
            throw new InvalidOperationException("A verified individual provider customer and identification are required.");
        var endpoint = "/api/external/customer/" + Uri.EscapeDataString(providerCustomerId.Trim());
        // Only the previously empty TIN field may be updated on a VERIFIED
        // individual. Do not resend or rewrite already verified identity data.
        // The actual value exists only in the outbound request body, never
        // the provider audit request or stored response.
        var wireBody = new JsonObject { ["tin"] = tin };
        var auditBody = JsonSerializer.Serialize(new
        {
            customerProfileId,
            providerCustomerId,
            tin = "***REDACTED***"
        });
        return SendAsync<JsonObject, BlaaizCustomerEnvelope>(
            HttpMethod.Put,
            endpoint,
            wireBody,
            auditBody,
            null, null, null, RedactIndividualCustomerResponse, ct,
            sensitiveValue: tin,
            suppressIndividualCustomerDetails: true);
    }

    public Task<BlaaizApiResult<BlaaizKycUploadUrlResponse>> RequestKycUploadUrlAsync(
        BlaaizKycUploadUrlRequest request,
        Guid customerProfileId,
        CancellationToken ct = default)
    {
        var auditBody = JsonSerializer.Serialize(new
        {
            customer_id = request.CustomerId,
            file_category = request.FileCategory,
            customerProfileId
        });

        return SendAsync<BlaaizKycUploadUrlRequest, BlaaizKycUploadUrlResponse>(
            HttpMethod.Post,
            "/api/external/file/get-presigned-url",
            request,
            auditBody,
            null,
            null,
            null,
            RedactUploadUrlResponse,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizMessageResponse>> AttachCustomerFilesAsync(
        string providerCustomerId,
        BlaaizAttachCustomerFilesRequest request,
        Guid customerProfileId,
        CancellationToken ct = default)
    {
        var endpoint = $"/api/external/customer/{Uri.EscapeDataString(providerCustomerId)}/files";
        var auditBody = JsonSerializer.Serialize(new
        {
            customerProfileId,
            providerCustomerId,
            id_file = request.IdentityFileId,
            id_file_back = request.IdentityBackFileId,
            proof_of_address_file = request.ProofOfAddressFileId,
            liveness_check_file = request.LivenessCheckFileId
        });

        return SendAsync<BlaaizAttachCustomerFilesRequest, BlaaizMessageResponse>(
            HttpMethod.Post,
            endpoint,
            request,
            auditBody,
            null,
            null,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizCustomerEnvelope>> CreateBusinessCustomerAsync(
        BlaaizCreateCustomerRequest request,
        Guid businessProfileId,
        CancellationToken ct = default)
    {
        var auditBody = CreateBusinessCustomerAuditBody(request, businessProfileId);

        return SendAsync<BlaaizCreateCustomerRequest, BlaaizCustomerEnvelope>(
            HttpMethod.Post,
            "/api/external/customer",
            request,
            auditBody,
            null,
            null,
            null,
            RedactCustomerResponse,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizCustomerEnvelope>> UpdateBusinessCustomerAsync(
        string providerCustomerId,
        BlaaizCreateCustomerRequest request,
        Guid businessProfileId,
        CancellationToken ct = default)
    {
        var endpoint = $"/api/external/customer/{Uri.EscapeDataString(providerCustomerId)}";
        // Scope is creation-only; upgrades have their own provider endpoint.
        // Copy the wire payload so a caller's creation request is not mutated.
        var updateBody = JsonSerializer.SerializeToNode(request, SerializerOptions)!.AsObject();
        updateBody.Remove("kyb_scope");
        var auditBody = JsonNode.Parse(CreateBusinessCustomerAuditBody(request, businessProfileId))!.AsObject();
        auditBody.Remove(nameof(request.KybScope));

        return SendAsync<JsonObject, BlaaizCustomerEnvelope>(
            HttpMethod.Put,
            endpoint,
            updateBody,
            auditBody.ToJsonString(),
            null,
            null,
            null,
            RedactCustomerResponse,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizCustomerEnvelope>> GetBusinessCustomerAsync(
        string providerCustomerId,
        Guid businessProfileId,
        CancellationToken ct = default)
    {
        var endpoint = $"/api/external/customer/{Uri.EscapeDataString(providerCustomerId)}";

        return SendAsync<object, BlaaizCustomerEnvelope>(
            HttpMethod.Get,
            endpoint,
            null,
            JsonSerializer.Serialize(new { businessProfileId, providerCustomerId }),
            null,
            null,
            null,
            RedactCustomerResponse,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizUploadUrlEnvelope>> RequestBusinessOwnerUploadUrlAsync(
        string providerCustomerId,
        string providerOwnerId,
        BlaaizOwnerUploadUrlRequest request,
        Guid businessProfileId,
        CancellationToken ct = default)
    {
        var endpoint = $"/api/external/customer/{Uri.EscapeDataString(providerCustomerId)}/owner/{Uri.EscapeDataString(providerOwnerId)}/file/presigned-url";

        return SendAsync<BlaaizOwnerUploadUrlRequest, BlaaizUploadUrlEnvelope>(
            HttpMethod.Post,
            endpoint,
            request,
            JsonSerializer.Serialize(new
            {
                businessProfileId,
                providerCustomerId,
                providerOwnerId,
                file_category = request.FileCategory
            }),
            null,
            null,
            null,
            RedactUploadUrlResponse,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizBusinessOwnerEnvelope>> AttachBusinessOwnerFilesAsync(
        string providerCustomerId,
        string providerOwnerId,
        BlaaizOwnerFilesRequest request,
        Guid businessProfileId,
        CancellationToken ct = default)
    {
        var endpoint = $"/api/external/customer/{Uri.EscapeDataString(providerCustomerId)}/owner/{Uri.EscapeDataString(providerOwnerId)}/files";

        return SendAsync<BlaaizOwnerFilesRequest, BlaaizBusinessOwnerEnvelope>(
            HttpMethod.Post,
            endpoint,
            request,
            JsonSerializer.Serialize(new
            {
                businessProfileId,
                providerCustomerId,
                providerOwnerId,
                id_document_front = request.IdDocumentFront,
                id_document_back = request.IdDocumentBack
            }),
            null,
            null,
            null,
            RedactCustomerResponse,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizUploadUrlEnvelope>> RequestBusinessDocumentUploadUrlAsync(
        string providerCustomerId,
        Guid businessProfileId,
        CancellationToken ct = default)
    {
        var endpoint = $"/api/external/customer/{Uri.EscapeDataString(providerCustomerId)}/document/presigned-url";

        return SendAsync<object, BlaaizUploadUrlEnvelope>(
            HttpMethod.Post,
            endpoint,
            null,
            JsonSerializer.Serialize(new { businessProfileId, providerCustomerId }),
            null,
            null,
            null,
            RedactUploadUrlResponse,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizBusinessDocumentEnvelope>> RegisterBusinessDocumentAsync(
        string providerCustomerId,
        BlaaizBusinessDocumentRequest request,
        Guid businessProfileId,
        CancellationToken ct = default)
    {
        var endpoint = $"/api/external/customer/{Uri.EscapeDataString(providerCustomerId)}/document";

        return SendAsync<BlaaizBusinessDocumentRequest, BlaaizBusinessDocumentEnvelope>(
            HttpMethod.Post,
            endpoint,
            request,
            JsonSerializer.Serialize(new
            {
                businessProfileId,
                providerCustomerId,
                type = request.Type,
                name = request.Name,
                file_id = request.FileId,
                description = request.Description
            }),
            null,
            null,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizCustomerEnvelope>> SubmitBusinessCustomerAsync(
        string providerCustomerId,
        Guid businessProfileId,
        CancellationToken ct = default)
    {
        var endpoint = $"/api/external/customer/{Uri.EscapeDataString(providerCustomerId)}/submit";

        return SendAsync<object, BlaaizCustomerEnvelope>(
            HttpMethod.Post,
            endpoint,
            null,
            JsonSerializer.Serialize(new { businessProfileId, providerCustomerId }),
            null,
            null,
            null,
            RedactCustomerResponse,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizVirtualBankAccountEnvelope>> CreateVirtualBankAccountAsync(
        BlaaizVirtualBankAccountRequest request,
        Guid? businessCustomerId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.WalletId))
            throw new InvalidOperationException("Blaaiz wallet ID is required.");

        if (string.IsNullOrWhiteSpace(request.CustomerId))
            throw new InvalidOperationException("Blaaiz customer ID is required.");

        return SendAsync<BlaaizVirtualBankAccountRequest, BlaaizVirtualBankAccountEnvelope>(
            HttpMethod.Post,
            "/api/external/virtual-bank-account",
            request,
            JsonSerializer.Serialize(new
            {
                wallet_id = request.WalletId,
                customer_id = request.CustomerId,
                businessCustomerId
            }),
            null,
            null,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizVirtualBankAccountEnvelope>> GetVirtualBankAccountsAsync(
        string walletId,
        string customerId,
        Guid? businessCustomerId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(walletId))
            throw new InvalidOperationException("Blaaiz wallet ID is required.");

        if (string.IsNullOrWhiteSpace(customerId))
            throw new InvalidOperationException("Blaaiz customer ID is required.");

        var endpoint =
            "/api/external/virtual-bank-account" +
            $"?wallet_id={Uri.EscapeDataString(walletId.Trim())}" +
            $"&customer_id={Uri.EscapeDataString(customerId.Trim())}";

        return SendAsync<object, BlaaizVirtualBankAccountEnvelope>(
            HttpMethod.Get,
            endpoint,
            null,
            JsonSerializer.Serialize(new { walletId, customerId, businessCustomerId }),
            null,
            null,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizCardCollectionResponse>> InitiateCardCollectionAsync(
        BlaaizCardCollectionRequest request,
        Guid transferId,
        Guid collectionId,
        CancellationToken ct = default)
    {
        var auditBody = JsonSerializer.Serialize(new
        {
            method = request.Method,
            request.Amount,
            wallet_id = request.WalletId,
            customer_id = request.CustomerId,
            card_holder_name = request.CardHolderName,
            card_number = MaskCardNumber(request.CardNumber),
            expiry = request.Expiry,
            cvc = "***REDACTED***",
            request.Phone,
            redirect_url = request.RedirectUrl
        });

        return SendAsync<BlaaizCardCollectionRequest, BlaaizCardCollectionResponse>(
            HttpMethod.Post,
            "/api/external/collection",
            request,
            auditBody,
            transferId,
            collectionId,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizInteracMoneyResponse>> InitiateInteracMoneyRequestAsync(
        BlaaizInteracMoneyRequest request,
        Guid transferId,
        Guid collectionId,
        CancellationToken ct = default)
    {
        var auditBody = JsonSerializer.Serialize(request, SerializerOptions);

        return SendAsync<BlaaizInteracMoneyRequest, BlaaizInteracMoneyResponse>(
            HttpMethod.Post,
            "/api/external/collection/interac-money-request",
            request,
            auditBody,
            transferId,
            collectionId,
            null,
            null,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizPayoutResponse>> InitiatePayoutAsync(
        BlaaizPayoutRequest request,
        Guid? transferId,
        Guid payoutId,
        CancellationToken ct = default)
    {
        var auditBody = JsonSerializer.Serialize(new
        {
            wallet_id = request.WalletId,
            customer_id = request.CustomerId,
            method = request.Method,
            from_currency_id = request.FromCurrencyId,
            to_currency_id = request.ToCurrencyId,
            from_amount = request.FromAmount,
            to_amount = request.ToAmount,
            merchant_reference = request.MerchantReference,
            type = request.RecipientType,
            phone_number = request.PhoneNumber,
            email = request.Email,
            interac_first_name = request.InteracFirstName,
            interac_last_name = request.InteracLastName,
            bank_id = request.BankId,
            bank_name = request.BankName,
            account_name = request.AccountName,
            account_number = MaskSensitive(request.AccountNumber ?? ""),
            routing_number = MaskSensitive(request.RoutingNumber ?? ""),
            swift_code = MaskSensitive(request.SwiftCode ?? ""),
            sort_code = MaskSensitive(request.SortCode ?? ""),
            iban = MaskSensitive(request.Iban ?? ""),
            country = request.Country,
            wallet_address = MaskSensitive(request.WalletAddress ?? ""),
            wallet_token = request.WalletToken,
            wallet_network = request.WalletNetwork,
            note = request.Note
        }, SerializerOptions);

        return SendAsync<BlaaizPayoutRequest, BlaaizPayoutResponse>(
            HttpMethod.Post,
            "/api/external/payout",
            request,
            auditBody,
            transferId,
            null,
            payoutId,
            null,
            ct);
    }

    public Task<BlaaizApiResult<BlaaizTransactionEnvelope>> GetTransactionAsync(
        string providerTransactionIdOrReference,
        Guid? transferId = null,
        Guid? collectionId = null,
        Guid? payoutId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerTransactionIdOrReference))
        {
            throw new InvalidOperationException("Provider transaction ID or reference is required.");
        }

        var endpoint = $"/api/external/transaction/{Uri.EscapeDataString(providerTransactionIdOrReference.Trim())}";

        return SendAsync<object, BlaaizTransactionEnvelope>(
            HttpMethod.Get,
            endpoint,
            null,
            JsonSerializer.Serialize(new
            {
                providerTransactionIdOrReference,
                transferId,
                collectionId,
                payoutId
            }),
            transferId,
            collectionId,
            payoutId,
            null,
            ct);
    }

    private static string CreateBusinessCustomerAuditBody(
        BlaaizCreateCustomerRequest request,
        Guid businessProfileId)
    {
        return JsonSerializer.Serialize(new
        {
            businessProfileId,
            request.Type,
            request.BusinessName,
            request.TradingName,
            request.BusinessType,
            request.RegistrationNumber,
            request.IncorporationCountry,
            request.IncorporationDate,
            request.IndustryType,
            request.BusinessDescription,
            request.Website,
            request.SourceOfFunds,
            request.EstimatedAnnualRevenue,
            request.ExpectedMonthlyPayments,
            request.AccountPurpose,
            request.KybScope,
            request.Email,
            request.Country,
            request.Phone,
            tin = MaskSensitive(request.Tin ?? ""),
            request.Street,
            request.City,
            request.State,
            request.ZipCode,
            request.OperatingCountry,
            request.OperatingStreet,
            request.OperatingCity,
            request.OperatingState,
            request.OperatingZipCode,
            owners = request.Owners?.Select(x => new
            {
                x.Id,
                x.FirstName,
                x.LastName,
                x.Email,
                x.DateOfBirth,
                x.Nationality,
                x.Country,
                x.Title,
                x.OwnershipPercentage,
                x.HasControl,
                x.IsSigner,
                x.IsBeneficialOwner,
                x.IdDocumentType,
                id_document_number = MaskSensitive(x.IdDocumentNumber),
                x.IdDocumentCountry,
                x.IdExpiryDate,
                x.IsPep
            })
        }, SerializerOptions);
    }

    private async Task<BlaaizApiResult<TResponse>> SendAsync<TRequest, TResponse>(
        HttpMethod method,
        string endpoint,
        TRequest? requestBody,
        string? auditRequestBody,
        Guid? relatedTransferId,
        Guid? relatedCollectionId,
        Guid? relatedPayoutId,
        Func<string, string>? responseSanitizer,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? additionalHeaders = null,
        bool useInteracRegistrationReadToken = false,
        bool useFeeReadToken = false,
        string? sensitiveValue = null,
        bool suppressIndividualCustomerDetails = false)
    {
        if (useInteracRegistrationReadToken && method != HttpMethod.Get)
            throw new InvalidOperationException("The Interac registration read token can be used only for GET requests.");
        if (useFeeReadToken && (useInteracRegistrationReadToken || method != HttpMethod.Post ||
            endpoint != "/api/external/fees/breakdown"))
            throw new InvalidOperationException("The fee-read token is restricted to the Blaaiz fee-breakdown endpoint.");

        var requestLogId = await _auditService.StartAsync(
            ProviderCode.Blaaiz,
            endpoint,
            method.Method,
            JsonSerializer.Serialize(new
            {
                authorization = "Bearer ***REDACTED***",
                contentType = requestBody is null ? null : "application/json",
                idempotencyKey = additionalHeaders?.ContainsKey("Idempotency-Key") == true
                    ? "***PRESENT***"
                    : null
            }),
            auditRequestBody,
            relatedTransferId,
            relatedCollectionId,
            relatedPayoutId,
            ct);

        var stopwatch = Stopwatch.StartNew();

        try
        {
            var token = useFeeReadToken
                ? await _tokenService.GetFeeReadAccessTokenAsync(ct)
                : useInteracRegistrationReadToken
                    ? await _tokenService.GetInteracAutoDepositReadAccessTokenAsync(ct)
                    : await _tokenService.GetAccessTokenAsync(ct);

            using var request = new HttpRequestMessage(method, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (additionalHeaders is not null)
            {
                foreach (var header in additionalHeaders)
                {
                    if (header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Authorization header overrides are not allowed.");

                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            if (requestBody is not null)
            {
                var json = JsonSerializer.Serialize(requestBody, SerializerOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            using var response = await _httpClient.SendAsync(request, ct);
            var rawResponse = await response.Content.ReadAsStringAsync(ct);
            var auditResponse = responseSanitizer?.Invoke(rawResponse) ?? rawResponse;
            if (!string.IsNullOrEmpty(sensitiveValue))
                auditResponse = auditResponse.Replace(sensitiveValue, "***REDACTED***", StringComparison.Ordinal);
            stopwatch.Stop();

            if (!response.IsSuccessStatusCode)
            {
                var providerError = BlaaizErrorDetails.Read(
                    rawResponse, $"Blaaiz request failed with HTTP {(int)response.StatusCode}.",
                    BlaaizErrorDetails.ResponseReference(response));
                var message = suppressIndividualCustomerDetails
                    ? "Blaaiz could not complete the individual-customer request. Review it using its correlation reference."
                    : BlaaizErrorDetails.Safe(providerError.Format(), sensitiveValue);
                if (useInteracRegistrationReadToken && response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                    message = "Blaaiz denied Interac registration reads. Confirm interac-auto-deposit-email:read and API/IP access are authorized for the current provider connection.";

                await _auditService.FailAsync(
                    requestLogId,
                    (int)response.StatusCode,
                    auditResponse,
                    message,
                    stopwatch.ElapsedMilliseconds,
                    ct);

                throw new ProviderIntegrationException(
                    message,
                    (int)response.StatusCode,
                    auditResponse,
                    requestLogId,
                    // A sensitive identifier must never come back through the
                    // validation-error payload or exception metadata.
                    validationErrors: sensitiveValue is null && !suppressIndividualCustomerDetails
                        ? BlaaizValidationErrors.Read(endpoint, (int)response.StatusCode, rawResponse)
                        : null,
                    // Provider-supplied diagnostic metadata may echo a submitted
                    // identifier. Omit it entirely on the sensitive PUT path.
                    providerErrorCode: sensitiveValue is null && !suppressIndividualCustomerDetails ? providerError.Code : null,
                    providerRequestReference: sensitiveValue is null && !suppressIndividualCustomerDetails ? providerError.ProviderRequestReference : null);
            }

            TResponse? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<TResponse>(rawResponse, SerializerOptions);
            }
            catch (JsonException ex)
            {
                var message = suppressIndividualCustomerDetails
                    ? "Blaaiz returned an incompatible individual-customer response."
                    : $"Blaaiz returned an incompatible JSON response at {ex.Path ?? "$"}.";

                await _auditService.FailAsync(
                    requestLogId,
                    (int)response.StatusCode,
                    auditResponse,
                    suppressIndividualCustomerDetails ? message : $"{message} {ex.Message}",
                    stopwatch.ElapsedMilliseconds,
                    ct);

                throw new ProviderIntegrationException(
                    message,
                    (int)response.StatusCode,
                    auditResponse,
                    requestLogId,
                    suppressIndividualCustomerDetails ? null : ex);
            }
            if (parsed is null)
            {
                const string message = "Blaaiz returned an invalid JSON response.";

                await _auditService.FailAsync(
                    requestLogId,
                    (int)response.StatusCode,
                    auditResponse,
                    message,
                    stopwatch.ElapsedMilliseconds,
                    ct);

                throw new ProviderIntegrationException(
                    message,
                    (int)response.StatusCode,
                    auditResponse,
                    requestLogId);
            }

            await _auditService.CompleteAsync(
                requestLogId,
                (int)response.StatusCode,
                auditResponse,
                stopwatch.ElapsedMilliseconds,
                ct);

            return new BlaaizApiResult<TResponse>(parsed, auditResponse, requestLogId);
        }
        catch (ProviderIntegrationException ex) when (ex.RequestLogId != requestLogId)
        {
            // Authentication has its own audit record. Also link that failure
            // to this transfer's intended operation, without copying OAuth bodies.
            stopwatch.Stop();
            var message = suppressIndividualCustomerDetails
                ? "Blaaiz could not authorize the individual-customer request."
                : BlaaizErrorDetails.Safe(ex.Message, sensitiveValue);
            await _auditService.FailAsync(requestLogId, ex.ProviderStatusCode, null,
                message, stopwatch.ElapsedMilliseconds, CancellationToken.None);
            throw new ProviderIntegrationException(message, ex.ProviderStatusCode, null,
                requestLogId, suppressIndividualCustomerDetails ? null : ex,
                sensitiveValue is null && !suppressIndividualCustomerDetails ? ex.ValidationErrors : null,
                sensitiveValue is null && !suppressIndividualCustomerDetails ? ex.ProviderErrorCode : null,
                sensitiveValue is null && !suppressIndividualCustomerDetails ? ex.ProviderRequestReference : null);
        }
        catch (ProviderIntegrationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();

            await _auditService.FailAsync(
                requestLogId,
                null,
                null,
                suppressIndividualCustomerDetails ? "The individual-customer request did not return a confirmed result."
                    : BlaaizErrorDetails.Safe(ex.Message, sensitiveValue),
                stopwatch.ElapsedMilliseconds,
                CancellationToken.None);

            throw new ProviderIntegrationException(
                "Unable to communicate with Blaaiz.",
                requestLogId: requestLogId,
                innerException: suppressIndividualCustomerDetails ? null : ex);
        }
    }

    private static string RedactIndividualCustomerResponse(string rawResponse)
    {
        string? id = null, type = null, status = null;
        try
        {
            using var document = JsonDocument.Parse(rawResponse);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                if (data.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.String &&
                    Guid.TryParse(idValue.GetString(), out var parsedId) && parsedId != Guid.Empty)
                    id = parsedId.ToString("D");
                if (data.TryGetProperty("type", out var typeValue) && typeValue.ValueKind == JsonValueKind.String &&
                    typeValue.GetString() == "individual") type = "individual";
                if (data.TryGetProperty("verification_status", out var statusValue) && statusValue.ValueKind == JsonValueKind.String &&
                    (statusValue.GetString() is "PENDING" or "PROCESSING" or "VERIFIED" or "REJECTED")) status = statusValue.GetString();
            }
        }
        catch (JsonException) { /* Malformed bodies are omitted too, never retained as diagnostics. */ }
        return JsonSerializer.Serialize(new { data = new { id, type, verification_status = status }, details_omitted = true });
    }

    private static string RedactCustomerResponse(string rawResponse) =>
        RedactJsonProperties(
            rawResponse,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "id_number",
                "id_document_number",
                "tin",
                "tax_identification_number"
            },
            "***REDACTED***");

    private static string RedactUploadUrlResponse(string rawResponse) =>
        RedactJsonProperties(
            rawResponse,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "url" },
            "***PRESIGNED_URL_REDACTED***");

    private static string RedactJsonProperties(
        string rawJson,
        IReadOnlySet<string> propertyNames,
        string replacement)
    {
        try
        {
            var node = JsonNode.Parse(rawJson);
            if (node is null) return rawJson;

            RedactNode(node, propertyNames, replacement);
            return node.ToJsonString(SerializerOptions);
        }
        catch (JsonException)
        {
            return rawJson;
        }
    }

    private static void RedactNode(
        JsonNode node,
        IReadOnlySet<string> propertyNames,
        string replacement)
    {
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(x => x.Key).ToList())
            {
                if (propertyNames.Contains(key))
                {
                    obj[key] = replacement;
                    continue;
                }

                if (obj[key] is JsonNode child)
                {
                    RedactNode(child, propertyNames, replacement);
                }
            }

            return;
        }

        if (node is JsonArray array)
        {
            foreach (var child in array)
            {
                if (child is not null)
                {
                    RedactNode(child, propertyNames, replacement);
                }
            }
        }
    }

    private static string MaskSensitive(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length <= 4)
        {
            return "****";
        }

        return $"***{value[^4..]}";
    }

    private static string MaskCardNumber(string cardNumber)
    {
        var digits = new string(cardNumber.Where(char.IsDigit).ToArray());
        return digits.Length >= 4 ? $"************{digits[^4..]}" : "****";
    }
}
