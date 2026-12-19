using RateMyAzureDR.Models;

namespace RateMyAzureDR.Services;

/// <summary>
/// A realistic sample estate so the app can be explored (and tested end to end) without Azure
/// credentials. Every grade band from A to F appears, plus one subscription with nothing to grade.
/// </summary>
public static class DemoDataService
{
    public const string TenantId = "00000000-0000-0000-0000-00000000demo";
    public const string SubProd = "11111111-1111-1111-1111-111111111111";
    public const string SubPortal = "22222222-2222-2222-2222-222222222222";
    public const string SubShared = "33333333-3333-3333-3333-333333333333";
    public const string SubData = "44444444-4444-4444-4444-444444444444";
    public const string SubDevTest = "55555555-5555-5555-5555-555555555555";
    public const string SubLegacy = "66666666-6666-6666-6666-666666666666";
    public const string SubSandbox = "77777777-7777-7777-7777-777777777777";

    /// <summary>Fixed "now" so the sample estate always produces the same grades.</summary>
    public static readonly DateTimeOffset Now = new(2026, 12, 14, 09, 00, 00, TimeSpan.Zero);

    private static readonly (string Id, string Name)[] Subs =
    [
        (SubProd, "Contoso Production"),
        (SubPortal, "Contoso Customer Portal"),
        (SubShared, "Contoso Shared Services"),
        (SubData, "Contoso Data Platform"),
        (SubDevTest, "Contoso Dev/Test"),
        (SubLegacy, "Contoso Legacy Apps"),
        (SubSandbox, "Contoso Sandbox"),
    ];

    public static List<SubscriptionInfo> Subscriptions() =>
        Subs.Select(s => new SubscriptionInfo { SubscriptionId = s.Id, DisplayName = s.Name, State = "Enabled", TenantId = TenantId }).ToList();

    public static Dictionary<string, TenantInfo> Tenants() => new(StringComparer.OrdinalIgnoreCase)
    {
        [TenantId] = new TenantInfo { TenantId = TenantId, DisplayName = "Contoso Ltd (demo)", DefaultDomain = "contoso.onmicrosoft.com" }
    };

    public static Dictionary<string, DrSubscriptionSummary> Summaries() =>
        Estate().ToDictionary(s => s.SubscriptionId, s => new DrSubscriptionSummary
        {
            SubscriptionId = s.SubscriptionId,
            ComputeCount = s.Resources.Count(r => r.IsCompute),
            DataCount = s.Resources.Count(r => r.IsData),
            VaultCount = s.Vaults.Count
        }, StringComparer.OrdinalIgnoreCase);

    public static DrScanResult Scan(IReadOnlyCollection<string> subscriptionIds)
    {
        var wanted = new HashSet<string>(subscriptionIds, StringComparer.OrdinalIgnoreCase);
        var result = new DrScanResult
        {
            SubscriptionIds = subscriptionIds.ToList(),
            Subscriptions = Estate().Where(s => wanted.Contains(s.SubscriptionId)).ToList(),
            IsSampleData = true
        };
        DrDiscoveryService.Finalize(result, Now);
        return result;
    }

    // ── Builders ─────────────────────────────────────────────────────────────

    private static string Id(string sub, string rg, string provider, string name) =>
        $"/subscriptions/{sub}/resourceGroups/{rg}/providers/{provider}/{name}";

    private static DrResource Vm(string sub, string rg, string name, bool zonal, string? replicatedTo = null,
        string health = "Normal", int? drilledDaysAgo = null, string vault = "", string region = "uksouth") => new()
    {
        Id = Id(sub, rg, "Microsoft.Compute/virtualMachines", name),
        Name = name, ResourceGroup = rg, SubscriptionId = sub, Location = region,
        Kind = DrResourceKind.VirtualMachine, Sku = "Standard_D4s_v5",
        ZoneResilient = zonal, ZoneDetail = zonal ? "Zonal" : "Availability set",
        RegionProtected = replicatedTo is not null,
        RegionDetail = replicatedTo is null ? "Not replicated" : $"Site Recovery → {replicatedTo}",
        SecondaryRegion = replicatedTo ?? "",
        ReplicationHealth = replicatedTo is null ? "" : health,
        RpoSeconds = replicatedTo is null ? null : health == "Critical" ? 14400 : 45,
        LastTestFailover = replicatedTo is not null && drilledDaysAgo is { } d ? Now.AddDays(-d) : null,
        VaultName = replicatedTo is null ? "" : vault
    };

    private static DrResource Res(string sub, string rg, DrResourceKind kind, string provider, string name, string sku,
        bool? zone, string zoneDetail, bool? regionProtected, string regionDetail, string secondary = "", string region = "uksouth") => new()
    {
        Id = Id(sub, rg, provider, name.Replace("/", "/databases/")),
        Name = name, ResourceGroup = rg, SubscriptionId = sub, Location = region, Kind = kind, Sku = sku,
        ZoneResilient = zone, ZoneDetail = zoneDetail, RegionProtected = regionProtected, RegionDetail = regionDetail, SecondaryRegion = secondary
    };

    private static DrResource Storage(string sub, string rg, string name, string redundancy) =>
        Res(sub, rg, DrResourceKind.StorageAccount, "Microsoft.Storage/storageAccounts", name, $"Standard_{redundancy}",
            redundancy.Contains("ZRS"), redundancy, redundancy.Contains("GRS") || redundancy.Contains("GZRS"), redundancy,
            redundancy.Contains("G") ? "ukwest" : "");

    private static DrResource Sql(string sub, string rg, string name, bool zone, string? failoverGroup = null, bool geoReplica = false) =>
        Res(sub, rg, DrResourceKind.SqlDatabase, "Microsoft.Sql/servers", name, "GP_Gen5_4",
            zone, zone ? "Zone redundant" : "Not zone redundant",
            failoverGroup is not null || geoReplica,
            failoverGroup is not null ? $"Failover group '{failoverGroup}'" : geoReplica ? "Active geo-replication" : "No geo-replica",
            failoverGroup is not null || geoReplica ? "ukwest" : "");

    private static DrVault Vault(string sub, string rg, string name, string redundancy, bool? crr, int replicated = 0, int? plans = 0, string region = "uksouth") => new()
    {
        Id = Id(sub, rg, "Microsoft.RecoveryServices/vaults", name),
        Name = name, ResourceGroup = rg, SubscriptionId = sub, Location = region,
        StorageRedundancy = redundancy, CrossRegionRestore = crr, ReplicatedItemCount = replicated, RecoveryPlanCount = plans
    };

    private static DrRoutingProfile Route(string sub, string rg, string name, string type, int? endpoints) => new()
    {
        Id = Id(sub, rg, type == "Traffic Manager" ? "Microsoft.Network/trafficManagerProfiles" : "Microsoft.Cdn/profiles", name),
        Name = name, ResourceGroup = rg, Type = type, EndpointCount = endpoints
    };

    // ── The estate ───────────────────────────────────────────────────────────

    public static List<DrSubscription> Estate() =>
    [
        // A — everything replicated, zonal, drilled and routed.
        new()
        {
            SubscriptionId = SubProd, Name = "Contoso Production", ServiceHealthAlert = true,
            Resources =
            [
                Vm(SubProd, "rg-erp-prod", "vm-erp-app-01", true, "ukwest", drilledDaysAgo: 34, vault: "rsv-asr-ukwest"),
                Vm(SubProd, "rg-erp-prod", "vm-erp-app-02", true, "ukwest", drilledDaysAgo: 34, vault: "rsv-asr-ukwest"),
                Vm(SubProd, "rg-erp-prod", "vm-erp-web-01", true, "ukwest", drilledDaysAgo: 34, vault: "rsv-asr-ukwest"),
                Vm(SubProd, "rg-erp-prod", "vm-erp-web-02", true, "ukwest", drilledDaysAgo: 34, vault: "rsv-asr-ukwest"),
                Res(SubProd, "rg-shop-prod", DrResourceKind.AppServicePlan, "Microsoft.Web/serverfarms", "asp-shop-prod", "P1v3", true, "Zone redundant", null, ""),
                Sql(SubProd, "rg-erp-prod", "sql-erp-prod/erp", true, "fg-erp"),
                Sql(SubProd, "rg-shop-prod", "sql-shop-prod/orders", true, "fg-shop"),
                Res(SubProd, "rg-shop-prod", DrResourceKind.CosmosDb, "Microsoft.DocumentDB/databaseAccounts", "cosmos-shop-prod", "Standard", true, "Zone redundant", true, "2 regions", "ukwest"),
                Storage(SubProd, "rg-erp-prod", "sterpprodgzrs", "GZRS"),
                Storage(SubProd, "rg-shop-prod", "stshopprodmedia", "RAGZRS"),
            ],
            Vaults =
            [
                Vault(SubProd, "rg-backup-prod", "rsv-backup-prod", "GeoRedundant", true),
                Vault(SubProd, "rg-asr-ukwest", "rsv-asr-ukwest", "GeoRedundant", true, replicated: 4, plans: 2, region: "ukwest"),
            ],
            Routing = [Route(SubProd, "rg-edge-prod", "afd-contoso-prod", "Front Door", null)]
        },

        // B — solid, with a few loose ends (a storage account, a drill, Cross Region Restore).
        new()
        {
            SubscriptionId = SubPortal, Name = "Contoso Customer Portal", ServiceHealthAlert = true,
            Resources =
            [
                Vm(SubPortal, "rg-portal", "vm-portal-api-01", true, "ukwest", drilledDaysAgo: 70, vault: "rsv-portal"),
                Vm(SubPortal, "rg-portal", "vm-portal-api-02", true, "ukwest", drilledDaysAgo: 70, vault: "rsv-portal"),
                Vm(SubPortal, "rg-portal", "vm-portal-batch-01", false, "ukwest", drilledDaysAgo: 251, vault: "rsv-portal"),
                Res(SubPortal, "rg-portal", DrResourceKind.Aks, "Microsoft.ContainerService/managedClusters", "aks-portal", "Standard", true, "All node pools span zones", null, ""),
                Sql(SubPortal, "rg-portal", "sql-portal/customers", false, "fg-portal"),
                Storage(SubPortal, "rg-portal", "stportaldocs", "GZRS"),
                Storage(SubPortal, "rg-portal", "stportalexports", "LRS"),
            ],
            Vaults = [Vault(SubPortal, "rg-portal", "rsv-portal", "GeoRedundant", false, replicated: 3, plans: 1)],
            Routing = [Route(SubPortal, "rg-portal", "tm-portal", "Traffic Manager", 2)]
        },

        // C — good on paper, but one replica is in critical health (cap).
        new()
        {
            SubscriptionId = SubShared, Name = "Contoso Shared Services", ServiceHealthAlert = true,
            Resources =
            [
                Vm(SubShared, "rg-identity", "vm-adds-01", false, "ukwest", drilledDaysAgo: 62, vault: "rsv-shared"),
                Vm(SubShared, "rg-identity", "vm-adds-02", false, "ukwest", "Critical", drilledDaysAgo: 62, vault: "rsv-shared"),
                Sql(SubShared, "rg-itsm", "sql-itsm/tickets", false, geoReplica: true),
                Storage(SubShared, "rg-itsm", "stsharedartifacts", "GRS"),
            ],
            Vaults = [Vault(SubShared, "rg-backup-shared", "rsv-shared", "GeoRedundant", true, replicated: 2, plans: 1)]
        },

        // D — platform services only, none of them leaves the region (cap).
        new()
        {
            SubscriptionId = SubData, Name = "Contoso Data Platform", ServiceHealthAlert = false,
            Resources =
            [
                Res(SubData, "rg-lake", DrResourceKind.PostgreSql, "Microsoft.DBforPostgreSQL/flexibleServers", "psql-warehouse", "Standard_D8ds_v5", true, "Zone-redundant HA", false, "No geo-redundant backup or replica"),
                Res(SubData, "rg-lake", DrResourceKind.CosmosDb, "Microsoft.DocumentDB/databaseAccounts", "cosmos-telemetry", "Standard", false, "Not zone redundant", false, "Single region"),
                Sql(SubData, "rg-reporting", "sql-reporting/marts", false),
                Storage(SubData, "rg-lake", "stdatalakeraw", "LRS"),
                Storage(SubData, "rg-lake", "stdatalakecurated", "LRS"),
            ]
        },

        // E — backups can be restored elsewhere, nothing else can.
        new()
        {
            SubscriptionId = SubDevTest, Name = "Contoso Dev/Test", ServiceHealthAlert = true,
            Resources =
            [
                Vm(SubDevTest, "rg-dev", "vm-dev-build-01", true),
                Vm(SubDevTest, "rg-dev", "vm-dev-app-01", false),
                Vm(SubDevTest, "rg-test", "vm-test-app-01", false),
                Storage(SubDevTest, "rg-dev", "stdevartifacts", "GRS"),
                Storage(SubDevTest, "rg-test", "sttestdata", "LRS"),
            ],
            Vaults = [Vault(SubDevTest, "rg-dev", "rsv-devtest", "GeoRedundant", true)]
        },

        // F — single region, single zone, local backups, nobody told.
        new()
        {
            SubscriptionId = SubLegacy, Name = "Contoso Legacy Apps", ServiceHealthAlert = false,
            Resources =
            [
                Vm(SubLegacy, "rg-legacy", "vm-crm-app-01", false),
                Vm(SubLegacy, "rg-legacy", "vm-crm-sql-01", false),
                Vm(SubLegacy, "rg-legacy", "vm-fileserver-01", false),
                Vm(SubLegacy, "rg-legacy", "vm-print-01", false),
                Sql(SubLegacy, "rg-legacy", "sql-legacy/archive", false),
                Storage(SubLegacy, "rg-legacy", "stlegacyfiles", "LRS"),
            ],
            Vaults = [Vault(SubLegacy, "rg-legacy", "rsv-legacy", "LocallyRedundant", false)]
        },

        // Nothing to grade.
        new() { SubscriptionId = SubSandbox, Name = "Contoso Sandbox", ServiceHealthAlert = false },
    ];
}
