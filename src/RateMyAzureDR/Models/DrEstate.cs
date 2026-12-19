namespace RateMyAzureDR.Models;

public enum DrResourceKind
{
    VirtualMachine,
    ScaleSet,
    AppServicePlan,
    Aks,
    SqlDatabase,
    SqlManagedInstance,
    CosmosDb,
    PostgreSql,
    MySql,
    StorageAccount
}

public static class DrResourceKindExtensions
{
    public static string Label(this DrResourceKind kind) => kind switch
    {
        DrResourceKind.VirtualMachine => "Virtual machine",
        DrResourceKind.ScaleSet => "Scale set",
        DrResourceKind.AppServicePlan => "App Service plan",
        DrResourceKind.Aks => "AKS cluster",
        DrResourceKind.SqlDatabase => "SQL database",
        DrResourceKind.SqlManagedInstance => "SQL managed instance",
        DrResourceKind.CosmosDb => "Cosmos DB account",
        DrResourceKind.PostgreSql => "PostgreSQL server",
        DrResourceKind.MySql => "MySQL server",
        _ => "Storage account"
    };

    public static string PluralLabel(this DrResourceKind kind) => kind switch
    {
        DrResourceKind.Aks => "AKS clusters",
        _ => kind.Label() + "s"
    };

    public static bool IsCompute(this DrResourceKind kind) => kind <= DrResourceKind.Aks;
    public static bool IsData(this DrResourceKind kind) => kind > DrResourceKind.Aks;
    public static bool IsDatabase(this DrResourceKind kind) => kind.IsData() && kind != DrResourceKind.StorageAccount;
}

/// <summary>One workload component whose disaster recovery posture is assessed.</summary>
public sealed class DrResource
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ResourceGroup { get; set; } = string.Empty;
    public string SubscriptionId { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public DrResourceKind Kind { get; set; }
    public string Sku { get; set; } = string.Empty;

    /// <summary>true = survives the loss of one availability zone, false = it does not, null = unknown.</summary>
    public bool? ZoneResilient { get; set; }
    public string ZoneDetail { get; set; } = string.Empty;

    /// <summary>
    /// true = a copy exists in (or can fail over to) another region, false = single region, null = not readable.
    /// For virtual machines this means Azure Site Recovery replication; for data services geo-replication,
    /// a failover group, multiple write/read regions or geo-redundant storage.
    /// </summary>
    public bool? RegionProtected { get; set; }
    public string RegionDetail { get; set; } = string.Empty;
    public string SecondaryRegion { get; set; } = string.Empty;

    // ── Azure Site Recovery (virtual machines only) ──────────────────────────
    /// <summary>"Normal", "Warning", "Critical" or empty when not replicated.</summary>
    public string ReplicationHealth { get; set; } = string.Empty;
    public DateTimeOffset? LastTestFailover { get; set; }
    public int? RpoSeconds { get; set; }
    public string VaultName { get; set; } = string.Empty;

    public bool IsVm => Kind == DrResourceKind.VirtualMachine;
    public bool IsCompute => Kind.IsCompute();
    public bool IsData => Kind.IsData();
    public string KindLabel => Kind.Label();

    public bool HealthCritical => ReplicationHealth.Equals("Critical", StringComparison.OrdinalIgnoreCase);
    public bool HealthWarning => ReplicationHealth.Equals("Warning", StringComparison.OrdinalIgnoreCase);

    /// <summary>A test failover completed within the drill window.</summary>
    public bool DrilledWithin(DateTimeOffset now, TimeSpan window) =>
        LastTestFailover is { } t && now - t <= window;
}

/// <summary>A Recovery Services vault: where VM backups live and where Site Recovery replication is managed.</summary>
public sealed class DrVault
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ResourceGroup { get; set; } = string.Empty;
    public string SubscriptionId { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;

    /// <summary>"GeoRedundant", "ZoneRedundant", "LocallyRedundant" or empty when unknown.</summary>
    public string StorageRedundancy { get; set; } = string.Empty;
    public bool? CrossRegionRestore { get; set; }
    public int ReplicatedItemCount { get; set; }

    /// <summary>Site Recovery recovery plans in the vault; null when they could not be read.</summary>
    public int? RecoveryPlanCount { get; set; }

    public bool IsGeoRedundant => StorageRedundancy.StartsWith("Geo", StringComparison.OrdinalIgnoreCase) || StorageRedundancy.StartsWith("ReadAccessGeo", StringComparison.OrdinalIgnoreCase);
    public bool IsLocallyRedundant => StorageRedundancy.StartsWith("Local", StringComparison.OrdinalIgnoreCase);

    public string RedundancyLabel => StorageRedundancy.ToLowerInvariant() switch
    {
        "georedundant" => "GRS",
        "readaccessgeozoneredundant" => "RA-GZRS",
        "zoneredundant" => "ZRS",
        "locallyredundant" => "LRS",
        "" => "unknown",
        _ => StorageRedundancy
    };
}

/// <summary>A global traffic router that can send users to a second region (Front Door or Traffic Manager).</summary>
public sealed class DrRoutingProfile
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ResourceGroup { get; set; } = string.Empty;

    /// <summary>"Front Door", "Front Door (classic)" or "Traffic Manager".</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Endpoints / backends behind the profile; null when Resource Graph does not expose them (Front Door Standard/Premium).</summary>
    public int? EndpointCount { get; set; }

    /// <summary>The profile can actually choose between more than one destination (or that cannot be told).</summary>
    public bool CanFailOver => EndpointCount is null or >= 2;
}

/// <summary>Everything the scan learned about one subscription: the unit that gets an A-F grade.</summary>
public sealed class DrSubscription
{
    public string SubscriptionId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    public List<DrResource> Resources { get; set; } = new();
    public List<DrVault> Vaults { get; set; } = new();
    public List<DrRoutingProfile> Routing { get; set; } = new();

    /// <summary>An enabled activity log alert on Service Health events exists; null when alerts could not be read.</summary>
    public bool? ServiceHealthAlert { get; set; }

    public IEnumerable<DrResource> VirtualMachines => Resources.Where(r => r.IsVm);
    public IEnumerable<DrResource> DataServices => Resources.Where(r => r.IsData);

    /// <summary>Recovery plans across the subscription's vaults; null when none of them could be read.</summary>
    public int? RecoveryPlanCount =>
        Vaults.Count == 0 ? 0 : Vaults.All(v => v.RecoveryPlanCount is null) ? null : Vaults.Sum(v => v.RecoveryPlanCount ?? 0);

    public List<string> Regions => Resources.Select(r => r.Location).Where(l => !string.IsNullOrEmpty(l))
        .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(l => l, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Nothing in the subscription has a disaster recovery posture to grade.</summary>
    public bool IsEmpty => Resources.Count == 0 && Vaults.Count == 0;
}

public sealed class DrFinding
{
    /// <summary>"High", "Medium" or "Info".</summary>
    public string Severity { get; set; } = "Info";
    public string Category { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string ResourceName { get; set; } = string.Empty;
    public string SubscriptionId { get; set; } = string.Empty;

    /// <summary>Concrete guidance on how to fix the finding.</summary>
    public string Fix { get; set; } = string.Empty;
}

/// <summary>Complete result of a disaster recovery scan across one or more subscriptions.</summary>
public sealed class DrScanResult
{
    public List<DrSubscription> Subscriptions { get; set; } = new();
    public List<DrFinding> Findings { get; set; } = new();
    public List<DrRating> Ratings { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public List<string> SubscriptionIds { get; set; } = new();
    public bool IsSampleData { get; set; }
    public DateTime CompletedAt { get; set; } = DateTime.Now;

    public IEnumerable<DrResource> AllResources => Subscriptions.SelectMany(s => s.Resources);

    /// <summary>Subscriptions in scope with nothing to grade.</summary>
    public List<DrSubscription> Unrated => Subscriptions.Where(s => s.IsEmpty).ToList();

    public DrSubscription? Subscription(string id) =>
        Subscriptions.FirstOrDefault(s => s.SubscriptionId.Equals(id, StringComparison.OrdinalIgnoreCase));

    public void Merge(DrScanResult other)
    {
        Subscriptions.AddRange(other.Subscriptions);
        Findings.AddRange(other.Findings);
        Ratings.AddRange(other.Ratings);
        Warnings.AddRange(other.Warnings);
        SubscriptionIds.AddRange(other.SubscriptionIds);
        IsSampleData |= other.IsSampleData;
    }
}
