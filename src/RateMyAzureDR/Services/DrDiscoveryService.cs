using System.Text.Json;
using RateMyAzureDR.Models;
using RateMyAzureDR.Services.Azure;
using static RateMyAzureDR.Services.Azure.Json;

namespace RateMyAzureDR.Services;

/// <summary>
/// Read-only discovery of everything the disaster recovery rating needs: workloads and their zone /
/// region protection (Azure Resource Graph), Recovery Services vaults, Site Recovery replicated items
/// and recovery plans (ARM), global routing profiles and Service Health alerts.
/// </summary>
public sealed class DrDiscoveryService
{
    public const string TypeVm = "microsoft.compute/virtualmachines";
    public const string TypeVmss = "microsoft.compute/virtualmachinescalesets";
    public const string TypePlan = "microsoft.web/serverfarms";
    public const string TypeAks = "microsoft.containerservice/managedclusters";
    public const string TypeSqlDb = "microsoft.sql/servers/databases";
    public const string TypeSqlMi = "microsoft.sql/managedinstances";
    public const string TypeCosmos = "microsoft.documentdb/databaseaccounts";
    public const string TypePostgres = "microsoft.dbforpostgresql/flexibleservers";
    public const string TypeMySql = "microsoft.dbformysql/flexibleservers";
    public const string TypeStorage = "microsoft.storage/storageaccounts";
    public const string TypeVault = "microsoft.recoveryservices/vaults";
    public const string TypeTrafficManager = "microsoft.network/trafficmanagerprofiles";
    public const string TypeFrontDoor = "microsoft.cdn/profiles";
    public const string TypeFrontDoorClassic = "microsoft.network/frontdoors";
    public const string TypeActivityAlert = "microsoft.insights/activitylogalerts";

    private const string SiteRecoveryApiVersion = "2023-08-01";

    private static readonly string[] ComputeTypes = [TypeVm, TypeVmss, TypePlan, TypeAks];
    private static readonly string[] DataTypes = [TypeSqlDb, TypeSqlMi, TypeCosmos, TypePostgres, TypeMySql, TypeStorage];
    private static readonly string[] SupportTypes = [TypeVault, TypeTrafficManager, TypeFrontDoor, TypeFrontDoorClassic, TypeActivityAlert];

    private static string In(IEnumerable<string> types) => string.Join(",", types.Select(t => $"'{t}'"));

    internal static readonly string SummaryQuery =
        $"Resources | where type in~ ({In(ComputeTypes.Concat(DataTypes).Append(TypeVault))}) | summarize cnt = count() by subscriptionId, type";

    internal static readonly string ResourceQuery =
        $"Resources | where type in~ ({In(ComputeTypes.Concat(DataTypes).Concat(SupportTypes))}) " +
        "| project id, name, type, kind, location, resourceGroup, subscriptionId, sku, zones, properties";

    private readonly IAzureApi _azure;
    private readonly ILogger<DrDiscoveryService> _logger;

    public DrDiscoveryService(IAzureApi azure, ILogger<DrDiscoveryService> logger)
    {
        _azure = azure;
        _logger = logger;
    }

    // ── Scope step: how much is there to assess per subscription ─────────────

    public async Task<Dictionary<string, DrSubscriptionSummary>> GetSummariesAsync(
        IReadOnlyCollection<string> subscriptionIds, string? tenantId, CancellationToken ct = default)
    {
        var result = subscriptionIds.ToDictionary(
            id => id, id => new DrSubscriptionSummary { SubscriptionId = id }, StringComparer.OrdinalIgnoreCase);
        if (subscriptionIds.Count == 0) return result;

        foreach (var row in await _azure.QueryResourceGraphAsync(SummaryQuery, subscriptionIds, tenantId, ct))
        {
            if (!result.TryGetValue(Str(row, "subscriptionId"), out var summary)) continue;
            var type = Str(row, "type").ToLowerInvariant();
            var count = Int(row, "cnt") ?? 0;
            if (type == TypeVault) summary.VaultCount += count;
            else if (ComputeTypes.Contains(type)) summary.ComputeCount += count;
            else summary.DataCount += count;
        }
        return result;
    }

    // ── Scan ─────────────────────────────────────────────────────────────────

    public async Task<DrScanResult> ScanAsync(
        IReadOnlyCollection<string> subscriptionIds, string? tenantId, Func<string, string> subscriptionName,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var result = new DrScanResult { SubscriptionIds = subscriptionIds.ToList() };
        if (subscriptionIds.Count == 0) return result;

        progress?.Report("Querying Azure Resource Graph…");
        var rows = await _azure.QueryResourceGraphAsync(ResourceQuery, subscriptionIds, tenantId, ct);
        result.Subscriptions = BuildSubscriptions(rows, subscriptionIds, subscriptionName);

        var vaults = result.Subscriptions.SelectMany(s => s.Vaults).ToList();
        if (vaults.Count > 0)
        {
            progress?.Report($"Reading Site Recovery replication from {vaults.Count} Recovery Services vault{(vaults.Count == 1 ? "" : "s")}…");
            var vms = result.AllResources.Where(r => r.IsVm).ToList();
            using var gate = new SemaphoreSlim(4);
            await Task.WhenAll(vaults.Select(async vault =>
            {
                await gate.WaitAsync(ct);
                try { await ReadSiteRecoveryAsync(vault, vms, result, tenantId, ct); }
                finally { gate.Release(); }
            }));
        }

        progress?.Report("Rating…");
        Finalize(result, DateTimeOffset.UtcNow);
        return result;
    }

    private async Task ReadSiteRecoveryAsync(DrVault vault, List<DrResource> vms, DrScanResult result, string? tenantId, CancellationToken ct)
    {
        try
        {
            var items = await _azure.GetArmListAsync(
                $"{AzureApi.ArmBase}{vault.Id}/replicationProtectedItems?api-version={SiteRecoveryApiVersion}", tenantId, ct);
            lock (result)
            {
                foreach (var item in items)
                    if (ApplyReplicatedItem(item, vault, vms)) vault.ReplicatedItemCount++;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read replicated items of vault {Vault}", vault.Name);
            lock (result)
                result.Warnings.Add($"Site Recovery replicated items of vault '{vault.Name}' could not be read; its virtual machines may show as not replicated. {ex.Message}");
        }

        try
        {
            var plans = await _azure.GetArmListAsync(
                $"{AzureApi.ArmBase}{vault.Id}/replicationRecoveryPlans?api-version={SiteRecoveryApiVersion}", tenantId, ct);
            vault.RecoveryPlanCount = plans.Count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read recovery plans of vault {Vault}", vault.Name);
            vault.RecoveryPlanCount = null;
        }
    }

    /// <summary>Computes findings and ratings once discovery (or the sample estate) is complete.</summary>
    public static void Finalize(DrScanResult result, DateTimeOffset now)
    {
        result.Findings = DrFindingsBuilder.Build(result, now);
        DrRatingService.RateAll(result, now);
    }

    // ── Parsing (internal so the tests can feed canned JSON) ─────────────────

    internal static List<DrSubscription> BuildSubscriptions(
        IEnumerable<JsonElement> rows, IEnumerable<string> subscriptionIds, Func<string, string> subscriptionName)
    {
        var subs = subscriptionIds.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(
            id => id, id => new DrSubscription { SubscriptionId = id, Name = subscriptionName(id) }, StringComparer.OrdinalIgnoreCase);
        var alertsSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = rows.ToList();

        // Replicas are not workloads of their own: they are the evidence that a primary is protected.
        var sqlGeoSecondaries = new List<(string Name, string Location)>();
        var replicaSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // source server ID -> replica location

        foreach (var row in list)
        {
            var type = Str(row, "type").ToLowerInvariant();
            var props = Obj(row, "properties");
            if (type == TypeSqlDb && Str(props, "secondaryType").Equals("Geo", StringComparison.OrdinalIgnoreCase))
                sqlGeoSecondaries.Add((Str(row, "name"), Str(row, "location")));
            if (type is TypePostgres or TypeMySql && !string.IsNullOrEmpty(Str(props, "sourceServerResourceId")))
                replicaSources[Str(props, "sourceServerResourceId")] = Str(row, "location");
        }

        foreach (var row in list)
        {
            if (!subs.TryGetValue(Str(row, "subscriptionId"), out var sub)) continue;
            var type = Str(row, "type").ToLowerInvariant();
            switch (type)
            {
                case TypeVault:
                    sub.Vaults.Add(ParseVault(row));
                    break;
                case TypeTrafficManager or TypeFrontDoor or TypeFrontDoorClassic:
                    if (ParseRouting(row) is { } profile) sub.Routing.Add(profile);
                    break;
                case TypeActivityAlert:
                    alertsSeen.Add(sub.SubscriptionId);
                    if (IsServiceHealthAlert(row)) sub.ServiceHealthAlert = true;
                    break;
                default:
                    if (ParseResource(row, sqlGeoSecondaries, replicaSources) is { } resource) sub.Resources.Add(resource);
                    break;
            }
        }

        // Activity log alerts are ordinary resources: when none came back, none exists.
        foreach (var sub in subs.Values)
            sub.ServiceHealthAlert ??= false;

        return subs.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static DrResource? ParseResource(
        JsonElement row, IReadOnlyCollection<(string Name, string Location)> sqlGeoSecondaries, IReadOnlyDictionary<string, string> replicaSources)
    {
        var type = Str(row, "type").ToLowerInvariant();
        var props = Obj(row, "properties");
        var sku = Obj(row, "sku");
        var zones = Arr(row, "zones").Count();
        var r = new DrResource
        {
            Id = Str(row, "id"),
            Name = Str(row, "name"),
            ResourceGroup = Str(row, "resourceGroup"),
            SubscriptionId = Str(row, "subscriptionId"),
            Location = Str(row, "location"),
            Sku = FirstNonEmpty(Str(sku, "name"), Str(sku, "tier"))
        };

        switch (type)
        {
            case TypeVm:
                r.Kind = DrResourceKind.VirtualMachine;
                r.Sku = Str(Obj(props, "hardwareProfile"), "vmSize");
                r.ZoneResilient = zones > 0;
                r.ZoneDetail = zones > 0 ? "Zonal" : Obj(props, "availabilitySet").ValueKind == JsonValueKind.Object ? "Availability set" : "Regional";
                r.RegionProtected = false; // set to true when a Site Recovery replicated item points at it
                r.RegionDetail = "Not replicated";
                break;

            case TypeVmss:
                r.Kind = DrResourceKind.ScaleSet;
                r.ZoneResilient = zones >= 2;
                r.ZoneDetail = zones >= 2 ? $"{zones} zones" : zones == 1 ? "Single zone" : "Regional";
                break;

            case TypePlan:
                var tier = Str(sku, "tier");
                // Consumption, free and shared plans cannot be made zone redundant and host nothing with an SLA.
                if (tier is "Dynamic" or "Free" or "Shared") return null;
                r.Kind = DrResourceKind.AppServicePlan;
                r.ZoneResilient = Bool(props, "zoneRedundant") ?? false;
                r.ZoneDetail = r.ZoneResilient == true ? "Zone redundant" : "Not zone redundant";
                break;

            case TypeAks:
                r.Kind = DrResourceKind.Aks;
                var pools = Arr(props, "agentPoolProfiles").ToList();
                r.ZoneResilient = pools.Count == 0 ? null : pools.All(p => ArrLen(p, "availabilityZones") >= 2);
                r.ZoneDetail = r.ZoneResilient switch { true => "All node pools span zones", false => "Node pool without zones", _ => "Unknown" };
                break;

            case TypeSqlDb:
                if (r.Name.Equals("master", StringComparison.OrdinalIgnoreCase)) return null;
                if (!string.IsNullOrEmpty(Str(props, "secondaryType"))) return null;
                r.Kind = DrResourceKind.SqlDatabase;
                r.Name = $"{ParentName(r.Id)}/{r.Name}";
                r.ZoneResilient = Bool(props, "zoneRedundant") ?? false;
                r.ZoneDetail = r.ZoneResilient == true ? "Zone redundant" : "Not zone redundant";
                var dbName = Str(row, "name");
                if (!string.IsNullOrEmpty(Str(props, "failoverGroupId")))
                {
                    r.RegionProtected = true;
                    r.RegionDetail = $"Failover group '{LastSegment(Str(props, "failoverGroupId"))}'";
                }
                else if (sqlGeoSecondaries.Any(s => s.Name.Equals(dbName, StringComparison.OrdinalIgnoreCase)
                             && !s.Location.Equals(r.Location, StringComparison.OrdinalIgnoreCase)))
                {
                    r.RegionProtected = true;
                    r.RegionDetail = "Active geo-replication";
                    r.SecondaryRegion = sqlGeoSecondaries.First(s => s.Name.Equals(dbName, StringComparison.OrdinalIgnoreCase)
                        && !s.Location.Equals(r.Location, StringComparison.OrdinalIgnoreCase)).Location;
                }
                else
                {
                    r.RegionProtected = false;
                    r.RegionDetail = "No geo-replica";
                }
                break;

            case TypeSqlMi:
                r.Kind = DrResourceKind.SqlManagedInstance;
                r.ZoneResilient = Bool(props, "zoneRedundant") ?? false;
                r.ZoneDetail = r.ZoneResilient == true ? "Zone redundant" : "Not zone redundant";
                r.RegionProtected = null; // failover group membership is not exposed through Resource Graph
                r.RegionDetail = "Failover group not readable";
                break;

            case TypeCosmos:
                r.Kind = DrResourceKind.CosmosDb;
                var locations = Arr(props, "locations").ToList();
                r.ZoneResilient = locations.Count == 0 ? null : locations.Any(l => Bool(l, "isZoneRedundant") == true);
                r.ZoneDetail = r.ZoneResilient switch { true => "Zone redundant", false => "Not zone redundant", _ => "Unknown" };
                r.RegionProtected = locations.Count == 0 ? null : locations.Count >= 2;
                r.RegionDetail = locations.Count >= 2 ? $"{locations.Count} regions" : "Single region";
                r.SecondaryRegion = string.Join(", ", locations.Skip(1).Select(l => Str(l, "locationName")));
                break;

            case TypePostgres or TypeMySql:
                // A replica is the protection of its source, not a workload of its own.
                if (!string.IsNullOrEmpty(Str(props, "sourceServerResourceId"))) return null;
                r.Kind = type == TypePostgres ? DrResourceKind.PostgreSql : DrResourceKind.MySql;
                r.ZoneResilient = Str(Obj(props, "highAvailability"), "mode").Equals("ZoneRedundant", StringComparison.OrdinalIgnoreCase);
                r.ZoneDetail = r.ZoneResilient == true ? "Zone-redundant HA" : "No zone-redundant HA";
                var geoBackup = Str(Obj(props, "backup"), "geoRedundantBackup").Equals("Enabled", StringComparison.OrdinalIgnoreCase);
                if (replicaSources.TryGetValue(r.Id, out var replicaLocation) && !replicaLocation.Equals(r.Location, StringComparison.OrdinalIgnoreCase))
                {
                    r.RegionProtected = true;
                    r.RegionDetail = "Cross-region read replica";
                    r.SecondaryRegion = replicaLocation;
                }
                else
                {
                    r.RegionProtected = geoBackup;
                    r.RegionDetail = geoBackup ? "Geo-redundant backup" : "No geo-redundant backup or replica";
                }
                break;

            case TypeStorage:
                r.Kind = DrResourceKind.StorageAccount;
                var skuName = Str(sku, "name");
                r.ZoneResilient = skuName.Contains("ZRS", StringComparison.OrdinalIgnoreCase);
                r.RegionProtected = skuName.Contains("GRS", StringComparison.OrdinalIgnoreCase) || skuName.Contains("GZRS", StringComparison.OrdinalIgnoreCase);
                r.ZoneDetail = r.RegionDetail = skuName.Contains('_') ? skuName[(skuName.IndexOf('_') + 1)..] : skuName;
                r.SecondaryRegion = Str(props, "secondaryLocation");
                break;

            default:
                return null;
        }
        return r;
    }

    /// <summary>"…/servers/sql-prod/databases/app" -> "sql-prod".</summary>
    private static string ParentName(string id)
    {
        var parts = id.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 ? parts[^3] : string.Empty;
    }

    internal static DrVault ParseVault(JsonElement row)
    {
        var redundancy = Obj(Obj(row, "properties"), "redundancySettings");
        var crr = Str(redundancy, "crossRegionRestore");
        return new DrVault
        {
            Id = Str(row, "id"),
            Name = Str(row, "name"),
            ResourceGroup = Str(row, "resourceGroup"),
            SubscriptionId = Str(row, "subscriptionId"),
            Location = Str(row, "location"),
            StorageRedundancy = Str(redundancy, "standardTierStorageRedundancy"),
            CrossRegionRestore = crr.ToLowerInvariant() switch { "enabled" => true, "disabled" => false, _ => null }
        };
    }

    internal static DrRoutingProfile? ParseRouting(JsonElement row)
    {
        var type = Str(row, "type").ToLowerInvariant();
        var props = Obj(row, "properties");
        var profile = new DrRoutingProfile { Id = Str(row, "id"), Name = Str(row, "name"), ResourceGroup = Str(row, "resourceGroup") };
        switch (type)
        {
            case TypeTrafficManager:
                profile.Type = "Traffic Manager";
                profile.EndpointCount = Arr(props, "endpoints")
                    .Count(e => !Str(Obj(e, "properties"), "endpointStatus").Equals("Disabled", StringComparison.OrdinalIgnoreCase));
                return profile;
            case TypeFrontDoorClassic:
                profile.Type = "Front Door (classic)";
                profile.EndpointCount = Arr(props, "backendPools").Sum(p => ArrLen(Obj(p, "properties"), "backends"));
                return profile;
            case TypeFrontDoor:
                // microsoft.cdn/profiles is also classic CDN; only Front Door SKUs route between origins.
                if (!Str(Obj(row, "sku"), "name").Contains("AzureFrontDoor", StringComparison.OrdinalIgnoreCase)) return null;
                profile.Type = "Front Door";
                profile.EndpointCount = null; // origins are child resources that Resource Graph does not return
                return profile;
            default:
                return null;
        }
    }

    internal static bool IsServiceHealthAlert(JsonElement row)
    {
        var props = Obj(row, "properties");
        if (Bool(props, "enabled") == false) return false;
        return Arr(Obj(props, "condition"), "allOf").Any(c =>
            Str(c, "field").Equals("category", StringComparison.OrdinalIgnoreCase) &&
            Str(c, "equals").Equals("ServiceHealth", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Marks the virtual machine a Site Recovery replicated item points at as replicated. Returns false when the item is not replicating.</summary>
    internal static bool ApplyReplicatedItem(JsonElement item, DrVault vault, IReadOnlyCollection<DrResource> vms)
    {
        var props = Obj(item, "properties");
        var details = Obj(props, "providerSpecificDetails");
        var state = Str(props, "protectionState");
        if (state.Contains("Failed", StringComparison.OrdinalIgnoreCase) || state.Equals("UnprotectedStatesBegin", StringComparison.OrdinalIgnoreCase))
            return false;

        var sourceId = Str(details, "fabricObjectId");
        var friendly = Str(props, "friendlyName");
        var vm = vms.FirstOrDefault(v => v.Id.Equals(sourceId, StringComparison.OrdinalIgnoreCase));
        if (vm is null && !string.IsNullOrEmpty(friendly))
        {
            // On-premises style providers carry no ARM ID; fall back to the name when it is unambiguous.
            var byName = vms.Where(v => v.Name.Equals(friendly, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byName.Count == 1) vm = byName[0];
        }
        if (vm is null) return true; // replicating, but the source is outside the scanned subscriptions

        var target = FirstNonEmpty(Str(details, "recoveryFabricLocation"), Str(props, "recoveryFabricFriendlyName"));
        vm.RegionProtected = true;
        vm.SecondaryRegion = target;
        vm.RegionDetail = string.IsNullOrEmpty(target) ? "Site Recovery" : $"Site Recovery → {target}";
        vm.ReplicationHealth = Str(props, "replicationHealth");
        vm.RpoSeconds = Int(details, "rpoInSeconds");
        vm.VaultName = vault.Name;
        vm.LastTestFailover = DateTimeOffset.TryParse(Str(props, "lastSuccessfulTestFailoverTime"), out var t) && t.Year > 1970 ? t : null;
        return true;
    }
}
