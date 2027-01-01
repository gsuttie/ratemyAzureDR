# RateMyAzureDR

Would your Azure estate survive losing a region? RateMyAzureDR reads the disaster recovery posture of the subscriptions you choose, grades each one **A to F**, and shows exactly which change lifts the grade.

It is a read-only Blazor Server app in two steps: **Scope** (tenant and subscriptions) → **Grades** (A–F per subscription, score breakdown, findings with fixes, workload inventory, fix scripts and Word / Markdown reports).

It is a sibling of RateMyAzureBackups and [RateMyWAF](https://github.com/gsuttie/ratemywaf): same layout, theme, wizard, grade bands and report pipeline, applied to disaster recovery.

## What it checks

| Area | What is read |
|---|---|
| Virtual machines | Azure Site Recovery replication to another region, replication health, last successful test failover, availability zone |
| Platform compute | Scale sets, App Service plans and AKS clusters: zone redundancy |
| Databases | Azure SQL (failover groups, active geo-replication, zone redundancy), SQL managed instance, Cosmos DB (regions, zone redundancy), PostgreSQL and MySQL flexible servers (zone-redundant HA, geo-redundant backup, cross-region read replicas) |
| Storage accounts | Redundancy: LRS / ZRS / GRS / GZRS |
| Recovery Services vaults | Storage redundancy, Cross Region Restore, replicated items, recovery plans |
| Failover routing | Azure Front Door and Traffic Manager profiles |
| Alerting | Activity log alerts on Service Health events |

## Scoring model

100 points across six weighted categories, mapped to a letter, with hard caps. One grade per subscription; the weakest subscription sets the overall grade.

| Category | Points | What earns it |
|---|---|---|
| VM replication | 25 | Virtual machines replicated to another region with Azure Site Recovery (pro-rated) |
| Data geo-replication | 25 | Databases and storage accounts with a copy in a second region (pro-rated) |
| Zone resilience | 15 | Compute and data that survive the loss of one availability zone (pro-rated) |
| Backup recoverability | 15 | Geo-redundant vault storage 9 · Cross Region Restore 6 |
| DR drills & plans | 10 | Test failover within the last 180 days 6 · a recovery plan 4 |
| Failover routing & alerts | 10 | Front Door / Traffic Manager 5 · Service Health alert 3 · healthy replication 2 |

Grade bands: **A** ≥ 90 · **B** ≥ 75 · **C** ≥ 60 · **D** ≥ 45 · **E** ≥ 30 · **F** below.

Caps: nothing can fail over to another region → at most **D** · any replication in critical health → at most **C** · replication never test-failed-over → at most **B** · every vault locally redundant → at most **B**.

A category with nothing to assess (for example VM replication in a subscription with no virtual machines) scores full marks. Settings the scan cannot read score half points and never trigger a cap. A subscription with no workloads and no vaults is listed as not graded. Every improvement is shown with the points it gains and the grade it would produce.

## Running it

Prerequisites: .NET 10 SDK, Azure CLI, and a signed-in account with Reader access to the subscriptions you want to scan.

```powershell
az login                       # optionally: az login --tenant <tenant-id>
cd src/RateMyAzureDR
dotnet run
```

Open <http://localhost:5230>, choose the subscriptions (those with workloads are listed first, with counts), scan, and read the grades.

No Azure access? Click **Try with sample data** on the home page. The app then runs on a built-in estate of seven subscriptions that covers every grade from A to F, without calling Azure.

### Authentication

> [!WARNING]
> **RateMyAzureDR has no login of its own.** Every visitor to the site uses the same Azure credential the app was started with. Run it on your own workstation, or put it behind authentication you control (for example App Service Easy Auth). Hosted with a managed identity and no auth in front, **anyone who can reach the URL can read every subscription that identity has access to.**

The app uses `AzureCliCredential` by default. Set `Azure:Credential` to `Default` (environment variable `Azure__Credential=Default`) to use `DefaultAzureCredential` when hosting it somewhere without the Azure CLI. The credential needs **Reader** on the subscriptions.

### What the scan reads

Everything is read-only:

- One Azure Resource Graph query for the workloads, vaults, routing profiles and activity log alerts in the selected subscriptions
- Two ARM `GET` calls per Recovery Services vault: `replicationProtectedItems` and `replicationRecoveryPlans`

RateMyAzureDR never modifies a resource. The fix scripts it generates are Azure CLI commands you review, complete and run yourself.

### Limits of the assessment

- Replication and redundancy show that a second copy exists, not that your recovery time and recovery point objectives are met. Only a failover drill proves that.
- VM replication is read from Azure Site Recovery. Machines protected by another product, or rebuilt from code, show as not replicated.
- Multi-region deployments of scale sets, App Service and AKS cannot be recognised from resource properties; they are assessed for zone resilience only.
- SQL managed instance failover groups and Front Door origins are not exposed through Resource Graph and are reported as unknown.
- A replica or vault in a subscription outside the selection is not seen. Site Recovery vaults often live in another subscription: include it in the scan.
- The model does not know which subscriptions are production. A dev/test subscription with no DR will grade low; leave it out of the selection if that is intended.

## Tests

```powershell
dotnet test
```

The suite covers the rating engine (the perfect subscription must keep producing 100/A; every cap and its lifting improvement has a test), the sample estate's grades, parsing of the Azure JSON shapes, the scan against a fake Azure API, findings, fix scripts, the reports in Word, HTML and Markdown, and the Blazor components (bUnit).

## Project layout

```
src/RateMyAzureDR/
  Components/Pages       Home, AssessPage
  Components/Shared      ScopeStep, GradesStep, StepBar, ReportModal, FixScriptModal, badges
  Services/
    DrRatingService      The A–F engine
    DrDiscoveryService   Resource Graph / ARM discovery and JSON parsing
    DrFindingsBuilder    Findings with remediation guidance
    DrReportService      Summary and Detailed reports (docx, HTML preview, Markdown)
    FixScriptService     Azure CLI remediation script per subscription
    DemoDataService      The sample estate
tests/RateMyAzureDR.Tests  xUnit + bUnit
```

## 🎥 Watch on YouTube

[![Testing Azure Zone Failures with Chaos Studio | Azure Greg](https://img.youtube.com/vi/-d5OVj9W0_0/hqdefault.jpg)](https://www.youtube.com/watch?v=-d5OVj9W0_0)

This video covers testing Azure zone failures with Chaos Studio, which relates to the disaster recovery and zone resilience checks in RateMyAzureDR.

[![Subscribe on YouTube](https://img.shields.io/badge/YouTube-Subscribe-red?logo=youtube)](https://www.youtube.com/@GregorSuttie?sub_confirmation=1) New Azure and GitHub videos every week.

## License

MIT — see [LICENSE](LICENSE).
