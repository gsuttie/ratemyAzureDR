using RateMyAzureDR.Models;

namespace RateMyAzureDR.Services;

/// <summary>
/// Per-circuit (scoped) state: the subscriptions visible to the credential, the user's selection and
/// the latest scan, so moving between the steps never loses anything.
/// </summary>
public sealed class SessionState
{
    private readonly AzureSubscriptionService _subscriptions;
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private bool _loaded;

    public SessionState(AzureSubscriptionService subscriptions) => _subscriptions = subscriptions;

    public HashSet<string> SelectedSubscriptionIds { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? SelectedTenantId { get; set; }
    public DrScanResult? Scan { get; set; }
    public string? ScanError { get; set; }
    public bool HasScan => Scan is not null;

    public List<SubscriptionInfo> Subscriptions { get; private set; } = new();
    public Dictionary<string, TenantInfo> Tenants { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? LoadError { get; private set; }
    public bool IsLoaded => _loaded;

    /// <summary>True when the app runs on built-in sample data instead of Azure.</summary>
    public bool DemoMode { get; set; }

    public async Task EnsureLoadedAsync(bool force = false, CancellationToken ct = default)
    {
        if (_loaded && !force) return;
        await _loadLock.WaitAsync(ct);
        try
        {
            if (_loaded && !force) return;
            LoadError = null;
            if (force) _subscriptions.Reset();
            try
            {
                Subscriptions = await _subscriptions.GetSubscriptionsAsync(ct);
                Tenants = await _subscriptions.GetTenantsAsync(ct);
                if (Subscriptions.Count == 0)
                    LoadError = "No subscriptions are visible to the current credential. Run 'az login' and make sure the account has Reader access.";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Subscriptions = new();
                LoadError = "Could not list subscriptions. Run 'az login' (optionally with --tenant <id>) in a terminal, then retry. Details: " + ex.Message;
            }
            _loaded = true;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    public string TenantName(string tenantId) =>
        Tenants.TryGetValue(tenantId, out var t) ? t.BestName : tenantId;
}
