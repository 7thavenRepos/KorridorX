namespace KorridorX.Configuration;

public sealed class SignaOptions
{
    public const string SectionName = "Signa";
    public bool IsEnabled { get; set; } = false;
    public bool AllowCustomerAssociation { get; set; } = false;
    public bool RequireProofOfAddress { get; set; } = true;
    public string ProviderBusinessId { get; set; } = "";
    public string? RedirectUrl { get; set; }
    public bool ReconciliationEnabled { get; set; } = true;
    public int ReconciliationIntervalSeconds { get; set; } = 60;
    public int ReconciliationBatchSize { get; set; } = 25;
    public int ReconciliationMinimumAgeSeconds { get; set; } = 30;
}
