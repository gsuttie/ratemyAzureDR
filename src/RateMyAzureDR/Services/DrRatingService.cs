using RateMyAzureDR.Models;

namespace RateMyAzureDR.Services;

/// <summary>
/// Pure, deterministic A-F rating calculator for one subscription's disaster recovery posture.
/// The weights follow the order in which a regional outage hurts: can the compute and the data come
/// up in another region at all, does a single zone failure take the workload down, can backups be
/// restored elsewhere, has failover ever been rehearsed, and will anyone be told and traffic be moved.
///
/// 100 points across six categories, mapped to grades
/// (A >= 90, B >= 75, C >= 60, D >= 45, E >= 30, F below), with hard caps:
/// nothing can fail over to another region = max D; any replication in critical health = max C;
/// replication never test-failed-over = max B; every vault locally redundant = max B.
/// </summary>
public static class DrRatingService
{
    // Category weights (sum = 100).
    public const int ReplicationPts = 25;
    public const int DataPts        = 25;
    public const int ZonePts        = 15;
    public const int BackupPts      = 15; // geo-redundant vault storage 9 + cross region restore 6
    public const int DrillPts       = 10; // recent test failover 6 + recovery plan 4
    public const int RoutingPts     = 10; // global routing 5 + service health alert 3 + replication health 2

    public const string ReplicationCategory = "VM replication";
    public const string DataCategory        = "Data geo-replication";
    public const string ZoneCategory        = "Zone resilience";
    public const string BackupCategory      = "Backup recoverability";
    public const string DrillCategory       = "DR drills & plans";
    public const string RoutingCategory     = "Failover routing & alerts";

    /// <summary>A test failover older than this no longer counts as a rehearsed recovery.</summary>
    public static readonly TimeSpan DrillWindow = TimeSpan.FromDays(180);

    /// <summary>Computes and stores one rating per non-empty subscription on the scan result.</summary>
    public static void RateAll(DrScanResult result, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        result.Ratings = result.Subscriptions.Where(s => !s.IsEmpty).Select(s => RateSubscription(s, at)).ToList();
    }

    /// <summary>Grade letter for a raw 0-100 score, before caps.</summary>
    public static string GradeForScore(int score) => score switch
    {
        >= 90 => "A",
        >= 75 => "B",
        >= 60 => "C",
        >= 45 => "D",
        >= 30 => "E",
        _ => "F"
    };

    public static string LabelForGrade(string grade) => grade switch
    {
        "A" => "Excellent",
        "B" => "Good",
        "C" => "Average",
        "D" => "Below Average",
        "E" => "Poor",
        _ => "Unacceptable"
    };

    /// <summary>Traffic-light colour for a grade (hex, with leading '#'). Green to dark red.</summary>
    public static string ColorForGrade(string grade) => grade switch
    {
        "A" => "#388E3C",
        "B" => "#7CB342",
        "C" => "#FBC02D",
        "D" => "#F57C00",
        "E" => "#E64A19",
        _ => "#C62828"
    };

    /// <summary>The A-F legend shown in the app and in the reports.</summary>
    public static readonly (string Grade, string Label, string Description)[] Legend =
    [
        ("A", "EXCELLENT", "Outstanding — exceeds expectations"),
        ("B", "GOOD", "Above average — meets most expectations"),
        ("C", "AVERAGE", "Satisfactory — meets basic expectations"),
        ("D", "BELOW AVERAGE", "Below expectations — needs improvement"),
        ("E", "POOR", "Far below expectations — significant improvement needed"),
        ("F", "UNACCEPTABLE", "Unacceptable — does not meet minimum requirements"),
    ];

    /// <summary>The worse (further down the alphabet) of two grades.</summary>
    public static string WorstGrade(string a, string b) =>
        string.CompareOrdinal(a, b) >= 0 ? a : b;

    /// <summary>Overall grade for a set of ratings: the weakest subscription sets the grade.</summary>
    public static DrRating? Worst(IEnumerable<DrRating> ratings) =>
        ratings.OrderByDescending(r => r.Grade, StringComparer.Ordinal).ThenBy(r => r.Score).FirstOrDefault();

    /// <summary>Points for a share of a maximum; a partial share never rounds to nothing or to full marks.</summary>
    internal static int Share(int max, double share)
    {
        var pts = (int)Math.Round(max * share);
        return share > 0 && share < 1 ? Math.Clamp(pts, 1, max - 1) : pts;
    }

    private static string Names(IEnumerable<DrResource> resources, int take = 4)
    {
        var list = resources.ToList();
        return string.Join(", ", list.Take(take).Select(r => $"'{r.Name}'")) + (list.Count > take ? $" (+{list.Count - take} more)" : "");
    }

    // ── The engine ───────────────────────────────────────────────────────────

    public static DrRating RateSubscription(DrSubscription s, DateTimeOffset now)
    {
        var vms = s.VirtualMachines.ToList();
        var replicated = vms.Where(v => v.RegionProtected == true).ToList();
        var data = s.DataServices.ToList();
        var geoData = data.Where(d => d.RegionProtected == true).ToList();

        var rating = new DrRating { TargetId = s.SubscriptionId, TargetName = s.Name, SubscriptionId = s.SubscriptionId };

        // Caps collected as (key, max grade, reason); improvements may lift one by key.
        var caps = new List<(string Key, string MaxGrade, string Reason)>();
        var improvements = new List<(DrImprovement Item, string? LiftsCapKey)>();

        void Improve(string action, int points, string? liftsCapKey = null)
        {
            if (points > 0)
                improvements.Add((new DrImprovement { Action = action, PointsGained = points }, liftsCapKey));
        }

        // A subscription where neither compute nor data can come up elsewhere has no DR, whatever else it scores.
        var failoverCandidates = vms.Count + data.Count;
        // Data services whose replication could not be read get the benefit of the doubt: unknown never caps.
        var noDr = failoverCandidates > 0 && replicated.Count == 0 && data.All(d => d.RegionProtected == false);
        if (noDr)
            caps.Add(("nodr", "D", "Nothing in this subscription can fail over to another region — a regional outage is a full outage."));

        // ── 1. VM replication (25) ───────────────────────────────────────────
        var replication = new DrRatingCategory { Name = ReplicationCategory, Possible = ReplicationPts };
        if (vms.Count == 0)
        {
            replication.Earned = ReplicationPts;
            replication.Details.Add("No virtual machines in this subscription — nothing to replicate.");
        }
        else
        {
            replication.Earned = Share(ReplicationPts, (double)replicated.Count / vms.Count);
            replication.Details.Add($"{replicated.Count} of {vms.Count} virtual machine{(vms.Count == 1 ? " is" : "s are")} replicated to another region with Azure Site Recovery.");
            var missing = vms.Where(v => v.RegionProtected != true).ToList();
            if (missing.Count > 0)
            {
                replication.Details.Add($"Not replicated: {Names(missing)}.");
                Improve($"Replicate the {missing.Count} virtual machine(s) without Site Recovery to a second region " +
                        "(or record that they are rebuilt from code and need no replica).",
                        ReplicationPts - replication.Earned, "nodr");
            }
        }
        rating.Categories.Add(replication);

        // ── 2. Data geo-replication (25) ─────────────────────────────────────
        var dataCat = new DrRatingCategory { Name = DataCategory, Possible = DataPts };
        if (data.Count == 0)
        {
            dataCat.Earned = DataPts;
            dataCat.Details.Add("No databases or storage accounts in this subscription — nothing to geo-replicate.");
        }
        else
        {
            var unknown = data.Count(d => d.RegionProtected is null);
            var single = data.Where(d => d.RegionProtected == false).ToList();
            dataCat.Earned = Share(DataPts, (geoData.Count + unknown * 0.5) / data.Count);
            dataCat.Details.Add($"{geoData.Count} of {data.Count} data service{(data.Count == 1 ? " has" : "s have")} a copy in another region.");
            if (unknown > 0)
                dataCat.Details.Add($"{unknown} could not be determined — half points awarded for those.");
            if (single.Count > 0)
            {
                dataCat.Details.Add($"Single region: {Names(single)}.");
                Improve($"Give the {single.Count} single-region data service(s) a copy in a second region " +
                        "(failover group or geo-replica for databases, GRS/GZRS for storage accounts).",
                        DataPts - dataCat.Earned, "nodr");
            }
        }
        rating.Categories.Add(dataCat);

        // ── 3. Zone resilience (15) ──────────────────────────────────────────
        var zone = new DrRatingCategory { Name = ZoneCategory, Possible = ZonePts };
        if (s.Resources.Count == 0)
        {
            zone.Earned = ZonePts;
            zone.Details.Add("No zone-capable resources in this subscription.");
        }
        else
        {
            var zonal = s.Resources.Count(r => r.ZoneResilient == true);
            var unknown = s.Resources.Count(r => r.ZoneResilient is null);
            var notZonal = s.Resources.Where(r => r.ZoneResilient == false).ToList();
            zone.Earned = Share(ZonePts, (zonal + unknown * 0.5) / s.Resources.Count);
            zone.Details.Add($"{zonal} of {s.Resources.Count} resource{(s.Resources.Count == 1 ? "" : "s")} survive the loss of an availability zone.");
            if (unknown > 0)
                zone.Details.Add($"{unknown} could not be determined — half points awarded for those.");
            if (notZonal.Count > 0)
            {
                zone.Details.Add($"Not zone resilient: {Names(notZonal)}.");
                Improve($"Move the {notZonal.Count} resource(s) that depend on a single zone to availability zones or zone-redundant SKUs.",
                        ZonePts - zone.Earned);
            }
        }
        rating.Categories.Add(zone);

        // ── 4. Backup recoverability (15) ────────────────────────────────────
        var backup = new DrRatingCategory { Name = BackupCategory, Possible = BackupPts };
        if (s.Vaults.Count == 0)
        {
            backup.Earned = BackupPts;
            backup.Details.Add("No Recovery Services vault in this subscription — backup storage is not assessed here.");
        }
        else
        {
            var geo = s.Vaults.Count(v => v.IsGeoRedundant);
            var unknownStorage = s.Vaults.Count(v => string.IsNullOrEmpty(v.StorageRedundancy));
            var geoPts = Share(9, (geo + unknownStorage * 0.5) / s.Vaults.Count);
            backup.Earned += geoPts;
            backup.Details.Add($"{geo} of {s.Vaults.Count} Recovery Services vault{(s.Vaults.Count == 1 ? " stores" : "s store")} backups geo-redundantly.");
            if (geoPts < 9)
            {
                var allLocal = s.Vaults.All(v => v.IsLocallyRedundant);
                if (allLocal)
                    caps.Add(("lrsbackup", "B", "Every Recovery Services vault is locally redundant — a regional outage loses the backups along with the workloads."));
                Improve("Store backups geo-redundantly (GRS): redundancy can only be changed on a vault with no protected items, so this usually means a new vault.",
                        9 - geoPts, allLocal ? "lrsbackup" : null);
            }

            var crr = s.Vaults.Count(v => v.CrossRegionRestore == true);
            var unknownCrr = s.Vaults.Count(v => v.CrossRegionRestore is null);
            var crrPts = Share(6, (crr + unknownCrr * 0.5) / s.Vaults.Count);
            backup.Earned += crrPts;
            backup.Details.Add($"Cross Region Restore is enabled on {crr} of {s.Vaults.Count}.");
            if (crrPts < 6)
                Improve("Enable Cross Region Restore on the geo-redundant vaults so backups can be restored in the paired region during an outage.", 6 - crrPts);
        }
        rating.Categories.Add(backup);

        // ── 5. DR drills & plans (10) ────────────────────────────────────────
        var drill = new DrRatingCategory { Name = DrillCategory, Possible = DrillPts };
        if (vms.Count == 0)
        {
            drill.Earned = DrillPts;
            drill.Details.Add("No virtual machines to drill. Failover rehearsals of platform services cannot be read from Azure — verify them by hand.");
        }
        else if (replicated.Count == 0)
        {
            drill.Details.Add("Nothing is replicated, so no failover can be rehearsed.");
        }
        else
        {
            var drilled = replicated.Where(v => v.DrilledWithin(now, DrillWindow)).ToList();
            var overdue = replicated.Except(drilled).ToList();
            var drillPts = Share(6, (double)drilled.Count / replicated.Count);
            drill.Earned += drillPts;
            drill.Details.Add($"{drilled.Count} of {replicated.Count} replicated VM{(replicated.Count == 1 ? " has" : "s have")} completed a test failover in the last {DrillWindow.Days} days.");
            if (overdue.Count > 0)
            {
                var never = replicated.All(v => v.LastTestFailover is null);
                if (never)
                    caps.Add(("untested", "B", "No replicated virtual machine has ever completed a test failover — the recovery is unproven."));
                drill.Details.Add($"Drill overdue: {Names(overdue)}.");
                Improve($"Run a test failover for the {overdue.Count} replicated VM(s) with no drill in the last {DrillWindow.Days} days.",
                        6 - drillPts, never ? "untested" : null);
            }

            switch (s.RecoveryPlanCount)
            {
                case > 0:
                    drill.Earned += 4;
                    drill.Details.Add($"{s.RecoveryPlanCount} recovery plan{(s.RecoveryPlanCount == 1 ? "" : "s")} define the failover order.");
                    break;
                case null:
                    drill.Earned += 2;
                    drill.Details.Add("Recovery plans could not be read — half points awarded.");
                    break;
                default:
                    drill.Details.Add("No recovery plan — failover is a manual, machine-by-machine job.");
                    Improve("Create a Site Recovery recovery plan that groups the replicated VMs and fails them over in the right order.", 4);
                    break;
            }
        }
        rating.Categories.Add(drill);

        // ── 6. Failover routing & alerts (10) ────────────────────────────────
        var routing = new DrRatingCategory { Name = RoutingCategory, Possible = RoutingPts };
        if (s.Routing.Any(p => p.CanFailOver))
        {
            routing.Earned += 5;
            routing.Details.Add($"Global routing is in place ({string.Join(", ", s.Routing.Where(p => p.CanFailOver).Take(3).Select(p => $"{p.Type} '{p.Name}'"))}).");
        }
        else if (s.Routing.Count > 0)
        {
            routing.Earned += 2;
            routing.Details.Add("A global routing profile exists but has fewer than two endpoints, so it cannot redirect traffic.");
            Improve("Add a second-region endpoint to the Traffic Manager / Front Door profile so traffic can actually be redirected.", 3);
        }
        else
        {
            routing.Details.Add("No Front Door or Traffic Manager profile — users cannot be redirected to a second region without a DNS change.");
            Improve("Put Azure Front Door or Traffic Manager in front of the public endpoints so traffic moves to the second region automatically.", 5);
        }

        switch (s.ServiceHealthAlert)
        {
            case true:
                routing.Earned += 3;
                routing.Details.Add("A Service Health alert notifies the team about regional incidents.");
                break;
            case null:
                routing.Earned += 1;
                routing.Details.Add("Service Health alerts could not be read.");
                break;
            default:
                routing.Details.Add("No Service Health alert — nobody is told when Azure declares a regional incident.");
                Improve("Create an activity log alert on Service Health events that notifies the on-call action group.", 3);
                break;
        }

        if (vms.Count == 0)
        {
            routing.Earned += 2;
        }
        else if (replicated.Count > 0)
        {
            var critical = replicated.Where(v => v.HealthCritical).ToList();
            var warning = replicated.Where(v => v.HealthWarning).ToList();
            if (critical.Count > 0)
            {
                routing.Details.Add($"Replication health is critical for {Names(critical)}.");
                caps.Add(("critical", "C", $"Replication health is critical for {critical.Count} virtual machine(s) — a failover now would lose data or fail."));
                Improve($"Resolve the critical replication health on {Names(critical)}.", 2, "critical");
            }
            else if (warning.Count > 0)
            {
                routing.Earned += 1;
                routing.Details.Add($"Replication health shows warnings for {Names(warning)}.");
                Improve($"Clear the replication health warnings on {Names(warning)}.", 1);
            }
            else
            {
                routing.Earned += 2;
                routing.Details.Add("Replication health is normal for every replicated VM.");
            }
        }
        rating.Categories.Add(routing);

        // ── Score, caps and grade ────────────────────────────────────────────
        rating.Score = rating.Categories.Sum(c => c.Earned);

        var scoreGrade = GradeForScore(rating.Score);
        var finalGrade = caps.Aggregate(scoreGrade, (g, cap) => WorstGrade(g, cap.MaxGrade));

        rating.Grade = finalGrade;
        rating.GradeLabel = LabelForGrade(finalGrade);
        rating.CapReason = finalGrade != scoreGrade
            ? caps.Where(c => c.MaxGrade == finalGrade).Select(c => c.Reason).FirstOrDefault()
            : null;

        // ── Resulting grade per improvement (score + points, minus any lifted cap) ──
        foreach (var (item, liftsCapKey) in improvements)
        {
            var newScore = Math.Min(100, rating.Score + item.PointsGained);
            var remainingCaps = caps.Where(c => c.Key != liftsCapKey);
            item.ResultingGrade = remainingCaps.Aggregate(GradeForScore(newScore), (g, cap) => WorstGrade(g, cap.MaxGrade));
        }
        rating.Improvements = improvements
            .Select(i => i.Item)
            .OrderByDescending(i => i.PointsGained)
            .ToList();

        return rating;
    }
}
