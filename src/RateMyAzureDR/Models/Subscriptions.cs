namespace RateMyAzureDR.Models;

public sealed class SubscriptionInfo
{
    public string SubscriptionId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
}

public sealed class TenantInfo
{
    public string TenantId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string DefaultDomain { get; set; } = string.Empty;

    public string BestName => string.IsNullOrWhiteSpace(DisplayName) ? TenantId : DisplayName;
}

/// <summary>Counts of disaster-recovery relevant resources in one subscription (from Azure Resource Graph).</summary>
public sealed class DrSubscriptionSummary
{
    public string SubscriptionId { get; set; } = string.Empty;
    public int ComputeCount { get; set; }
    public int DataCount { get; set; }
    public int VaultCount { get; set; }

    public bool IsRelevant => ComputeCount + DataCount + VaultCount > 0;
}
