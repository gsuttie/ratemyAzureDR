using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RateMyAzureDR.Models;
using RateMyAzureDR.Services;
using RateMyAzureDR.Services.Azure;
using Xunit;

namespace RateMyAzureDR.Tests;

public class DrDiscoveryParsingTests
{
    private const string Sub = "aaaaaaaa-0000-0000-0000-000000000001";
    private static string Rid(string provider, string name) => $"/subscriptions/{Sub}/resourceGroups/rg/providers/{provider}/{name}";

    private static JsonElement Row(string type, string name, string location, string extra = "", string? id = null) =>
        JsonDocument.Parse($$"""
        { "id": "{{id ?? Rid(type, name)}}", "name": "{{name}}", "type": "{{type}}", "location": "{{location}}",
          "resourceGroup": "rg", "subscriptionId": "{{Sub}}" {{(extra.Length > 0 ? "," + extra : "")}} }
        """).RootElement.Clone();

    private static List<JsonElement> Rows() =>
    [
        Row("microsoft.compute/virtualmachines", "vm-zonal", "uksouth", """ "zones": ["1"], "properties": { "hardwareProfile": { "vmSize": "Standard_D2s_v5" } } """),
        Row("microsoft.compute/virtualmachines", "vm-avset", "uksouth", """ "properties": { "availabilitySet": { "id": "/x" } } """),
        Row("microsoft.compute/virtualmachinescalesets", "vmss", "uksouth", """ "zones": ["1","2","3"], "properties": {} """),
        Row("microsoft.web/serverfarms", "asp-zr", "uksouth", """ "sku": { "name": "P1v3", "tier": "PremiumV3" }, "properties": { "zoneRedundant": true } """),
        Row("microsoft.web/serverfarms", "asp-consumption", "uksouth", """ "sku": { "name": "Y1", "tier": "Dynamic" }, "properties": {} """),
        Row("microsoft.containerservice/managedclusters", "aks", "uksouth", """ "properties": { "agentPoolProfiles": [ { "availabilityZones": ["1","2"] }, { "name": "user" } ] } """),
        Row("microsoft.sql/servers/databases", "master", "uksouth", """ "properties": {} """, Rid("Microsoft.Sql/servers", "sql1/databases/master")),
        Row("microsoft.sql/servers/databases", "fgdb", "uksouth", """ "properties": { "zoneRedundant": true, "failoverGroupId": "/x/failoverGroups/fg-1" } """, Rid("Microsoft.Sql/servers", "sql1/databases/fgdb")),
        Row("microsoft.sql/servers/databases", "geodb", "uksouth", """ "properties": {} """, Rid("Microsoft.Sql/servers", "sql1/databases/geodb")),
        Row("microsoft.sql/servers/databases", "geodb", "ukwest", """ "properties": { "secondaryType": "Geo" } """, Rid("Microsoft.Sql/servers", "sql2/databases/geodb")),
        Row("microsoft.sql/servers/databases", "lonely", "uksouth", """ "properties": {} """, Rid("Microsoft.Sql/servers", "sql1/databases/lonely")),
        Row("microsoft.sql/managedinstances", "mi", "uksouth", """ "properties": { "zoneRedundant": false } """),
        Row("microsoft.documentdb/databaseaccounts", "cosmos-2", "uksouth", """ "properties": { "locations": [ { "locationName": "UK South", "isZoneRedundant": true }, { "locationName": "UK West" } ] } """),
        Row("microsoft.documentdb/databaseaccounts", "cosmos-1", "uksouth", """ "properties": { "locations": [ { "locationName": "UK South" } ] } """),
        Row("microsoft.dbforpostgresql/flexibleservers", "pg-geo", "uksouth", """ "properties": { "highAvailability": { "mode": "ZoneRedundant" }, "backup": { "geoRedundantBackup": "Enabled" } } """),
        Row("microsoft.dbforpostgresql/flexibleservers", "pg-src", "uksouth", """ "properties": { "backup": { "geoRedundantBackup": "Disabled" } } """),
        Row("microsoft.dbforpostgresql/flexibleservers", "pg-replica", "ukwest", $$""" "properties": { "sourceServerResourceId": "{{Rid("microsoft.dbforpostgresql/flexibleservers", "pg-src")}}" } """),
        Row("microsoft.dbformysql/flexibleservers", "mysql", "uksouth", """ "properties": { "highAvailability": { "mode": "Disabled" }, "backup": { "geoRedundantBackup": "Disabled" } } """),
        Row("microsoft.storage/storageaccounts", "stlrs", "uksouth", """ "sku": { "name": "Standard_LRS" }, "properties": {} """),
        Row("microsoft.storage/storageaccounts", "stgrs", "uksouth", """ "sku": { "name": "Standard_RAGRS" }, "properties": { "secondaryLocation": "ukwest" } """),
        Row("microsoft.storage/storageaccounts", "stgzrs", "uksouth", """ "sku": { "name": "Standard_GZRS" }, "properties": {} """),
        Row("microsoft.storage/storageaccounts", "stzrs", "uksouth", """ "sku": { "name": "Standard_ZRS" }, "properties": {} """),
        Row("microsoft.recoveryservices/vaults", "rsv", "ukwest", """ "properties": { "redundancySettings": { "standardTierStorageRedundancy": "GeoRedundant", "crossRegionRestore": "Enabled" } } """),
        Row("microsoft.network/trafficmanagerprofiles", "tm", "global", """ "properties": { "endpoints": [ { "properties": { "endpointStatus": "Enabled" } }, { "properties": { "endpointStatus": "Disabled" } } ] } """),
        Row("microsoft.cdn/profiles", "afd", "global", """ "sku": { "name": "Premium_AzureFrontDoor" }, "properties": {} """),
        Row("microsoft.cdn/profiles", "cdn", "global", """ "sku": { "name": "Standard_Microsoft" }, "properties": {} """),
        Row("microsoft.insights/activitylogalerts", "sh", "global", """ "properties": { "enabled": true, "condition": { "allOf": [ { "field": "category", "equals": "ServiceHealth" } ] } } """),
    ];

    private static DrSubscription Build(IEnumerable<JsonElement>? rows = null) =>
        DrDiscoveryService.BuildSubscriptions(rows ?? Rows(), [Sub], _ => "Test sub").Single();

    private static DrResource R(DrSubscription s, string name) => s.Resources.Single(r => r.Name == name);

    [Fact]
    public void ComputeZoneResilienceIsReadFromZonesAndPlanSettings()
    {
        var s = Build();
        Assert.True(R(s, "vm-zonal").ZoneResilient);
        Assert.Equal("Standard_D2s_v5", R(s, "vm-zonal").Sku);
        Assert.False(R(s, "vm-avset").ZoneResilient);
        Assert.Equal("Availability set", R(s, "vm-avset").ZoneDetail);
        Assert.True(R(s, "vmss").ZoneResilient);
        Assert.True(R(s, "asp-zr").ZoneResilient);
        Assert.False(R(s, "aks").ZoneResilient); // one pool has no zones
        Assert.DoesNotContain(s.Resources, r => r.Name == "asp-consumption");
    }

    [Fact]
    public void SqlDatabasesUseFailoverGroupsAndGeoSecondaries()
    {
        var s = Build();
        Assert.DoesNotContain(s.Resources, r => r.Name.EndsWith("/master"));
        Assert.Equal(3, s.Resources.Count(r => r.Kind == DrResourceKind.SqlDatabase)); // the geo secondary is evidence, not a workload
        Assert.True(R(s, "sql1/fgdb").RegionProtected);
        Assert.Contains("fg-1", R(s, "sql1/fgdb").RegionDetail);
        Assert.True(R(s, "sql1/fgdb").ZoneResilient);
        Assert.True(R(s, "sql1/geodb").RegionProtected);
        Assert.Equal("ukwest", R(s, "sql1/geodb").SecondaryRegion);
        Assert.False(R(s, "sql1/lonely").RegionProtected);
        Assert.Null(R(s, "mi").RegionProtected);
    }

    [Fact]
    public void PlatformDataServicesAreReadForRegionsAndZones()
    {
        var s = Build();
        Assert.True(R(s, "cosmos-2").RegionProtected);
        Assert.True(R(s, "cosmos-2").ZoneResilient);
        Assert.False(R(s, "cosmos-1").RegionProtected);
        Assert.True(R(s, "pg-geo").RegionProtected);
        Assert.True(R(s, "pg-geo").ZoneResilient);
        Assert.True(R(s, "pg-src").RegionProtected);
        Assert.Equal("Cross-region read replica", R(s, "pg-src").RegionDetail);
        Assert.DoesNotContain(s.Resources, r => r.Name == "pg-replica");
        Assert.False(R(s, "mysql").RegionProtected);
        Assert.False(R(s, "mysql").ZoneResilient);
    }

    [Theory]
    [InlineData("stlrs", false, false)]
    [InlineData("stgrs", false, true)]
    [InlineData("stgzrs", true, true)]
    [InlineData("stzrs", true, false)]
    public void StorageRedundancyMapsToZoneAndRegion(string name, bool zone, bool region)
    {
        var st = R(Build(), name);
        Assert.Equal(zone, st.ZoneResilient);
        Assert.Equal(region, st.RegionProtected);
    }

    [Fact]
    public void VaultsRoutingAndAlertsAreParsed()
    {
        var s = Build();
        var vault = Assert.Single(s.Vaults);
        Assert.True(vault.IsGeoRedundant);
        Assert.True(vault.CrossRegionRestore);
        Assert.Equal(2, s.Routing.Count); // classic CDN is not a router
        Assert.Equal(1, s.Routing.Single(p => p.Type == "Traffic Manager").EndpointCount);
        Assert.False(s.Routing.Single(p => p.Type == "Traffic Manager").CanFailOver);
        Assert.True(s.Routing.Single(p => p.Type == "Front Door").CanFailOver);
        Assert.True(s.ServiceHealthAlert);
    }

    [Fact]
    public void NoServiceHealthAlertMeansFalse_AndDisabledAlertsDoNotCount()
    {
        Assert.False(Build(Rows().Where(r => r.GetProperty("name").GetString() != "sh")).ServiceHealthAlert);
        var disabled = Row("microsoft.insights/activitylogalerts", "sh", "global",
            """ "properties": { "enabled": false, "condition": { "allOf": [ { "field": "category", "equals": "ServiceHealth" } ] } } """);
        Assert.False(DrDiscoveryService.IsServiceHealthAlert(disabled));
    }

    [Fact]
    public void ReplicatedItemMarksItsVirtualMachine()
    {
        var s = Build();
        var vm = R(s, "vm-zonal");
        var item = JsonDocument.Parse($$"""
        { "properties": {
            "friendlyName": "vm-zonal", "protectionState": "Protected", "replicationHealth": "Warning",
            "lastSuccessfulTestFailoverTime": "2026-11-01T10:00:00Z",
            "providerSpecificDetails": { "fabricObjectId": "{{vm.Id.ToUpperInvariant()}}", "recoveryFabricLocation": "ukwest", "rpoInSeconds": 30 } } }
        """).RootElement;

        Assert.True(DrDiscoveryService.ApplyReplicatedItem(item, s.Vaults[0], s.Resources));
        Assert.True(vm.RegionProtected);
        Assert.Equal("ukwest", vm.SecondaryRegion);
        Assert.True(vm.HealthWarning);
        Assert.Equal(30, vm.RpoSeconds);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero), vm.LastTestFailover);
        Assert.Equal("rsv", vm.VaultName);
        Assert.False(R(s, "vm-avset").RegionProtected);
    }

    [Fact]
    public void FailedOrNeverTestedReplicationIsHandled()
    {
        var s = Build();
        var failed = JsonDocument.Parse("""{ "properties": { "friendlyName": "vm-avset", "protectionState": "EnableProtectionFailed" } }""").RootElement;
        Assert.False(DrDiscoveryService.ApplyReplicatedItem(failed, s.Vaults[0], s.Resources));
        Assert.False(R(s, "vm-avset").RegionProtected);

        // No ARM ID (name match) and the "never" sentinel date some API versions return.
        var byName = JsonDocument.Parse("""{ "properties": { "friendlyName": "vm-avset", "protectionState": "Protected", "replicationHealth": "Normal", "lastSuccessfulTestFailoverTime": "1601-01-01T00:00:00Z" } }""").RootElement;
        Assert.True(DrDiscoveryService.ApplyReplicatedItem(byName, s.Vaults[0], s.Resources));
        Assert.True(R(s, "vm-avset").RegionProtected);
        Assert.Null(R(s, "vm-avset").LastTestFailover);
    }

    /// <summary>Canned Azure: one Resource Graph answer, replicated items for the vault, recovery plans failing.</summary>
    private sealed class FakeAzure : IAzureApi
    {
        public List<string> Urls { get; } = [];

        public Task<List<JsonElement>> QueryResourceGraphAsync(string query, IReadOnlyCollection<string> subscriptionIds, string? tenantId, CancellationToken ct = default) =>
            Task.FromResult(query.Contains("summarize")
                ? new List<JsonElement>
                {
                    JsonDocument.Parse($$"""{ "subscriptionId": "{{Sub}}", "type": "microsoft.compute/virtualmachines", "cnt": 2 }""").RootElement,
                    JsonDocument.Parse($$"""{ "subscriptionId": "{{Sub}}", "type": "microsoft.storage/storageaccounts", "cnt": 4 }""").RootElement,
                    JsonDocument.Parse($$"""{ "subscriptionId": "{{Sub}}", "type": "microsoft.recoveryservices/vaults", "cnt": 1 }""").RootElement,
                }
                : Rows());

        public Task<List<JsonElement>> GetArmListAsync(string url, string? tenantId, CancellationToken ct = default)
        {
            Urls.Add(url);
            if (url.Contains("replicationRecoveryPlans")) throw new InvalidOperationException("HTTP 403");
            return Task.FromResult(new List<JsonElement>
            {
                JsonDocument.Parse($$"""{ "properties": { "protectionState": "Protected", "replicationHealth": "Normal", "providerSpecificDetails": { "fabricObjectId": "{{Rid("microsoft.compute/virtualmachines", "vm-zonal")}}" } } }""").RootElement
            });
        }

        public Task<JsonElement> GetArmAsync(string url, string? tenantId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<JsonElement> PostArmQueryAsync(string url, object body, string? tenantId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ScanJoinsSiteRecoveryAndSurvivesUnreadableRecoveryPlans()
    {
        var azure = new FakeAzure();
        var service = new DrDiscoveryService(azure, NullLogger<DrDiscoveryService>.Instance);

        var scan = await service.ScanAsync([Sub], null, _ => "Test sub");

        var sub = Assert.Single(scan.Subscriptions);
        Assert.True(sub.Resources.Single(r => r.Name == "vm-zonal").RegionProtected);
        Assert.Equal(1, sub.Vaults[0].ReplicatedItemCount);
        Assert.Null(sub.RecoveryPlanCount);
        Assert.Contains(azure.Urls, u => u.StartsWith("https://management.azure.com/subscriptions/") && u.Contains("/replicationProtectedItems?api-version="));
        Assert.Single(scan.Ratings);
        Assert.NotEmpty(scan.Findings);
    }

    [Fact]
    public async Task SummariesCountComputeDataAndVaults()
    {
        var service = new DrDiscoveryService(new FakeAzure(), NullLogger<DrDiscoveryService>.Instance);
        var summary = (await service.GetSummariesAsync([Sub, "other"], null))[Sub];
        Assert.Equal(2, summary.ComputeCount);
        Assert.Equal(4, summary.DataCount);
        Assert.Equal(1, summary.VaultCount);
        Assert.True(summary.IsRelevant);
        Assert.False((await service.GetSummariesAsync(["other"], null))["other"].IsRelevant);
    }
}
