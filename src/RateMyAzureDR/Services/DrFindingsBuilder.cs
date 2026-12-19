using RateMyAzureDR.Models;

namespace RateMyAzureDR.Services;

/// <summary>Turns the scanned estate into findings, each with the fix that closes it.</summary>
public static class DrFindingsBuilder
{
    public static int SeverityOrder(string severity) => severity switch { "High" => 0, "Medium" => 1, _ => 2 };

    public static string Age(DateTimeOffset now, DateTimeOffset then)
    {
        var span = now - then;
        if (span.TotalHours < 1) return "just now";
        if (span.TotalDays < 1) return $"{(int)span.TotalHours} h ago";
        return $"{(int)span.TotalDays} days ago";
    }

    private static string Names(IEnumerable<DrResource> resources, int take = 5)
    {
        var list = resources.ToList();
        return string.Join(", ", list.Take(take).Select(r => r.Name)) + (list.Count > take ? $" (+{list.Count - take} more)" : "");
    }

    public static List<DrFinding> Build(DrScanResult scan, DateTimeOffset now)
    {
        var findings = new List<DrFinding>();
        foreach (var s in scan.Subscriptions.Where(s => !s.IsEmpty))
        {
            void Add(string severity, string category, string message, string fix) => findings.Add(new DrFinding
            {
                Severity = severity, Category = category, Message = message, Fix = fix,
                ResourceName = s.Name, SubscriptionId = s.SubscriptionId
            });

            var vms = s.VirtualMachines.ToList();
            var replicated = vms.Where(v => v.RegionProtected == true).ToList();
            var unreplicated = vms.Where(v => v.RegionProtected != true).ToList();

            if (unreplicated.Count > 0)
                Add("High", DrRatingService.ReplicationCategory,
                    $"{unreplicated.Count} of {vms.Count} virtual machine(s) are not replicated to another region: {Names(unreplicated)}.",
                    "Open each VM → Disaster recovery, pick a target region and enable Azure Site Recovery replication. " +
                    "For stateless machines that are rebuilt from images or code, record that decision and keep the pipeline able to deploy to a second region.");

            foreach (var vm in replicated.Where(v => v.HealthCritical))
                Add("High", "Replication health",
                    $"Replication health is critical for '{vm.Name}'{(string.IsNullOrEmpty(vm.VaultName) ? "" : $" (vault '{vm.VaultName}')")}.",
                    "Open the replicated item in the Recovery Services vault, read the health errors and resolve them (commonly a full cache storage account, " +
                    "an outdated Mobility agent, or blocked outbound connectivity). Recovery points stop being created while health is critical.");

            foreach (var vm in replicated.Where(v => v.HealthWarning))
                Add("Medium", "Replication health",
                    $"Replication health shows a warning for '{vm.Name}'.",
                    "Review the warning on the replicated item (often a pending agent update or RPO above threshold) before it becomes critical.");

            var overdue = replicated.Where(v => !v.DrilledWithin(now, DrRatingService.DrillWindow)).ToList();
            if (overdue.Count > 0)
            {
                var never = overdue.Count(v => v.LastTestFailover is null);
                Add("Medium", DrRatingService.DrillCategory,
                    $"{overdue.Count} replicated VM(s) have no test failover in the last {DrRatingService.DrillWindow.Days} days" +
                    $"{(never > 0 ? $" ({never} never tested)" : "")}: {Names(overdue)}.",
                    "Run a test failover into an isolated virtual network, confirm the application starts and is reachable, then clean up the test failover. " +
                    "It does not affect production replication.");
            }

            if (replicated.Count > 0 && s.RecoveryPlanCount == 0)
                Add("Medium", DrRatingService.DrillCategory,
                    "Virtual machines are replicated but there is no recovery plan.",
                    "Create a recovery plan in the Recovery Services vault, group the machines by tier (data, application, web) and add any manual or scripted steps, " +
                    "so a failover is one orchestrated action instead of one per machine.");

            foreach (var group in s.DataServices.Where(d => d.RegionProtected == false).GroupBy(d => d.Kind))
            {
                var list = group.ToList();
                var kind = group.Key;
                Add(kind.IsDatabase() ? "High" : "Medium", DrRatingService.DataCategory,
                    $"{list.Count} {(list.Count == 1 ? kind.Label() : kind.PluralLabel()).ToLowerInvariant()} exist{(list.Count == 1 ? "s" : "")} in a single region only: {Names(list)}.",
                    DataFix(kind));
            }

            var unknownData = s.DataServices.Where(d => d.RegionProtected is null).ToList();
            if (unknownData.Count > 0)
                Add("Info", DrRatingService.DataCategory,
                    $"Geo-replication could not be determined for {unknownData.Count} data service(s): {Names(unknownData)}.",
                    "Check these by hand: the setting is not exposed through Azure Resource Graph for this resource type.");

            foreach (var group in s.Resources.Where(r => r.ZoneResilient == false).GroupBy(r => r.Kind))
            {
                var list = group.ToList();
                var kind = group.Key;
                Add(kind == DrResourceKind.StorageAccount ? "Info" : "Medium", DrRatingService.ZoneCategory,
                    $"{list.Count} {(list.Count == 1 ? kind.Label() : kind.PluralLabel()).ToLowerInvariant()} depend{(list.Count == 1 ? "s" : "")} on a single availability zone or datacentre: {Names(list)}.",
                    ZoneFix(kind));
            }

            foreach (var v in s.Vaults.Where(v => v.IsLocallyRedundant))
                Add("Medium", DrRatingService.BackupCategory,
                    $"Recovery Services vault '{v.Name}' stores backups locally redundant (LRS).",
                    "Backups in an LRS vault are lost with the region. Redundancy cannot be changed once items are protected, so create a geo-redundant vault and move protection to it.");

            foreach (var v in s.Vaults.Where(v => v.IsGeoRedundant && v.CrossRegionRestore == false))
                Add("Medium", DrRatingService.BackupCategory,
                    $"Cross Region Restore is not enabled on geo-redundant vault '{v.Name}'.",
                    "Vault → Properties → Backup configuration → enable Cross Region Restore. Without it, restores in the paired region only work after Microsoft declares a disaster.");

            if (s.ServiceHealthAlert == false)
                Add("Medium", DrRatingService.RoutingCategory,
                    "No Service Health alert is configured for this subscription.",
                    "Create an activity log alert with category 'Service Health' scoped to the subscription and link it to the on-call action group, " +
                    "so a regional incident starts the DR decision instead of a user complaint.");

            if (s.Routing.Count == 0)
                Add("Info", DrRatingService.RoutingCategory,
                    "No Azure Front Door or Traffic Manager profile was found.",
                    "If the subscription hosts public endpoints, front them with Front Door or Traffic Manager and health probes so traffic moves to the second region without a manual DNS change. " +
                    "Ignore this for subscriptions with internal-only workloads.");
            else if (!s.Routing.Any(p => p.CanFailOver))
                Add("Medium", DrRatingService.RoutingCategory,
                    $"Global routing profile '{s.Routing[0].Name}' has fewer than two endpoints.",
                    "Add the second-region endpoint to the profile (priority or weighted routing) so there is somewhere to send traffic when the primary fails.");
        }

        return findings.OrderBy(f => SeverityOrder(f.Severity)).ThenBy(f => f.ResourceName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string DataFix(DrResourceKind kind) => kind switch
    {
        DrResourceKind.SqlDatabase =>
            "Create a logical server in a second region and add the databases to a failover group (or configure active geo-replication) so the listener endpoint follows a failover.",
        DrResourceKind.SqlManagedInstance =>
            "Deploy a secondary managed instance in the paired region and join both to a failover group.",
        DrResourceKind.CosmosDb =>
            "Add a second region to the account (Replicate data globally) and enable service-managed failover.",
        DrResourceKind.PostgreSql or DrResourceKind.MySql =>
            "Enable geo-redundant backup (set at server creation) or add a read replica in another region that can be promoted.",
        _ =>
            "Change the account's redundancy to GRS or GZRS (Data management → Redundancy) so the data is copied to the paired region."
    };

    private static string ZoneFix(DrResourceKind kind) => kind switch
    {
        DrResourceKind.VirtualMachine =>
            "Redeploy the machines across availability zones (or into a zone-spanning scale set). A VM's zone cannot be changed in place; use the move-to-zone capability or redeploy from the disk.",
        DrResourceKind.ScaleSet => "Recreate the scale set across at least two availability zones; zones are set at creation.",
        DrResourceKind.AppServicePlan => "Use a Premium v2/v3/v4 plan with zone redundancy enabled and at least two instances.",
        DrResourceKind.Aks => "Add node pools that span availability zones and move workloads onto them; zones cannot be changed on an existing pool.",
        DrResourceKind.SqlDatabase or DrResourceKind.SqlManagedInstance => "Enable zone redundancy on the database / instance (supported tiers only).",
        DrResourceKind.CosmosDb => "Enable availability zones for the account's regions.",
        DrResourceKind.PostgreSql or DrResourceKind.MySql => "Enable zone-redundant high availability on the flexible server.",
        _ => "Convert the account to ZRS or GZRS so the data survives a zone failure."
    };
}
