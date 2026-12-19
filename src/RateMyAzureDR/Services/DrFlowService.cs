using RateMyAzureDR.Models;

namespace RateMyAzureDR.Services;

/// <summary>
/// Orchestrates the steps against either Azure or the built-in demo estate, so the UI never has to
/// know which one it is talking to.
/// </summary>
public sealed class DrFlowService
{
    private readonly SessionState _state;
    private readonly DrDiscoveryService _discovery;

    public DrFlowService(SessionState state, DrDiscoveryService discovery)
    {
        _state = state;
        _discovery = discovery;
    }

    public SessionState State => _state;

    public IReadOnlyList<SubscriptionInfo> Subscriptions =>
        _state.DemoMode ? DemoDataService.Subscriptions() : _state.Subscriptions;

    public string TenantName(string tenantId) =>
        _state.DemoMode ? DemoDataService.Tenants()[DemoDataService.TenantId].BestName : _state.TenantName(tenantId);

    public string SubscriptionName(string subscriptionId) =>
        Subscriptions.FirstOrDefault(s => s.SubscriptionId.Equals(subscriptionId, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? subscriptionId;

    public Task LoadSubscriptionsAsync(bool force = false, CancellationToken ct = default) =>
        _state.DemoMode ? Task.CompletedTask : _state.EnsureLoadedAsync(force, ct);

    public void EnterDemoMode() => Reset(demo: true);
    public void ExitDemoMode() => Reset(demo: false);

    private void Reset(bool demo)
    {
        _state.DemoMode = demo;
        _state.Scan = null;
        _state.ScanError = null;
        _state.SelectedSubscriptionIds.Clear();
        _state.SelectedTenantId = demo ? DemoDataService.TenantId : null;
    }

    public Task<Dictionary<string, DrSubscriptionSummary>> GetSummariesAsync(
        IReadOnlyCollection<string> subscriptionIds, string? tenantId, CancellationToken ct = default) =>
        _state.DemoMode
            ? Task.FromResult(DemoDataService.Summaries())
            : _discovery.GetSummariesAsync(subscriptionIds, tenantId, ct);

    public async Task<DrScanResult> ScanAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var ids = _state.SelectedSubscriptionIds.ToList();
        DrScanResult result;

        if (_state.DemoMode)
        {
            progress?.Report("Loading sample estate…");
            await Task.Delay(600, ct);
            result = DemoDataService.Scan(ids);
        }
        else
        {
            // Selections normally live in one tenant, but group defensively.
            var groups = Subscriptions
                .Where(s => _state.SelectedSubscriptionIds.Contains(s.SubscriptionId))
                .GroupBy(s => s.TenantId, StringComparer.OrdinalIgnoreCase)
                .ToList();
            result = new DrScanResult();
            foreach (var g in groups)
                result.Merge(await _discovery.ScanAsync(g.Select(s => s.SubscriptionId).ToList(), g.Key, SubscriptionName, progress, ct));
            result.CompletedAt = DateTime.Now;
        }

        _state.Scan = result;
        _state.ScanError = null;
        return result;
    }

    public DrReportContext ReportContext()
    {
        var subs = Subscriptions.Where(s => _state.SelectedSubscriptionIds.Contains(s.SubscriptionId))
            .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        var tenantId = subs.Select(s => s.TenantId).FirstOrDefault(t => !string.IsNullOrEmpty(t)) ?? _state.SelectedTenantId ?? "";
        var tenantName = string.IsNullOrEmpty(tenantId) ? "" : TenantName(tenantId);
        return new DrReportContext
        {
            CustomerName = tenantName,
            TenantName = tenantName,
            ReportAuthor = Environment.UserName,
            ScanDate = _state.Scan?.CompletedAt ?? DateTime.Now,
            Subscriptions = subs,
            Scan = _state.Scan
        };
    }
}
