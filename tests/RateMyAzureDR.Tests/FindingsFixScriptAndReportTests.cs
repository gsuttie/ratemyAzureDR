using RateMyAzureDR.Models;
using RateMyAzureDR.Services;
using Xunit;

namespace RateMyAzureDR.Tests;

public class FindingsFixScriptAndReportTests
{
    private static readonly List<string> AllSubs = DemoDataService.Subscriptions().Select(s => s.SubscriptionId).ToList();
    private static DrScanResult Scan(params string[] ids) => DemoDataService.Scan(ids.Length == 0 ? AllSubs : ids);
    private static DrSubscription Demo(string id) => DemoDataService.Estate().Single(s => s.SubscriptionId == id);

    private static DrReportContext Context(DrScanResult scan) => new()
    {
        CustomerName = "Contoso Ltd (demo)", TenantName = "Contoso Ltd (demo)", ReportAuthor = "tester",
        ScanDate = new DateTime(2026, 12, 14), Scan = scan,
        Subscriptions = DemoDataService.Subscriptions().Where(s => scan.SubscriptionIds.Contains(s.SubscriptionId)).ToList()
    };

    // ── Findings ─────────────────────────────────────────────────────────────

    [Fact]
    public void PerfectSubscriptionHasNoFindings() => Assert.Empty(Scan(DemoDataService.SubProd).Findings);

    [Fact]
    public void FindingsAreSortedBySeverityAndEachHasAFix()
    {
        var findings = Scan().Findings;
        Assert.NotEmpty(findings);
        Assert.Equal(findings.OrderBy(f => DrFindingsBuilder.SeverityOrder(f.Severity)).Select(f => f.Severity), findings.Select(f => f.Severity));
        Assert.All(findings, f => Assert.False(string.IsNullOrWhiteSpace(f.Fix)));
        Assert.All(findings, f => Assert.Contains(f.Severity, new[] { "High", "Medium", "Info" }));
    }

    [Fact]
    public void LegacySubscriptionRaisesTheExpectedFindings()
    {
        var findings = Scan(DemoDataService.SubLegacy).Findings;
        Assert.Contains(findings, f => f.Severity == "High" && f.Message.StartsWith("4 of 4 virtual machine(s) are not replicated"));
        Assert.Contains(findings, f => f.Severity == "High" && f.Message.Contains("sql database exists in a single region"));
        Assert.Contains(findings, f => f.Severity == "Medium" && f.Message.Contains("storage account exists in a single region"));
        Assert.Contains(findings, f => f.Message.Contains("'rsv-legacy' stores backups locally redundant"));
        Assert.Contains(findings, f => f.Message.Contains("No Service Health alert"));
        Assert.Contains(findings, f => f.Severity == "Info" && f.Message.Contains("Front Door or Traffic Manager"));
    }

    [Fact]
    public void ReplicationHealthAndOverdueDrillsAreReported()
    {
        Assert.Contains(Scan(DemoDataService.SubShared).Findings, f => f.Severity == "High" && f.Message.Contains("critical for 'vm-adds-02'"));
        var drill = Assert.Single(Scan(DemoDataService.SubPortal).Findings, f => f.Category == DrRatingService.DrillCategory);
        Assert.Contains("vm-portal-batch-01", drill.Message);
        Assert.DoesNotContain("never tested", drill.Message);
    }

    // ── Fix scripts ──────────────────────────────────────────────────────────

    [Fact]
    public void FixScriptOffersOnlyWhatApplies()
    {
        Assert.Empty(FixScriptService.Describe(Demo(DemoDataService.SubProd), DemoDataService.Now));

        var legacy = FixScriptService.Describe(Demo(DemoDataService.SubLegacy), DemoDataService.Now).Select(o => o.Key).ToList();
        Assert.Equal([FixScriptService.Replication, FixScriptService.Sql, FixScriptService.Storage, FixScriptService.ServiceHealth], legacy);

        var portal = FixScriptService.Describe(Demo(DemoDataService.SubPortal), DemoDataService.Now).Select(o => o.Key).ToList();
        Assert.Equal([FixScriptService.Storage, FixScriptService.CrossRegionRestore, FixScriptService.Drill], portal);
    }

    [Fact]
    public void FixScriptContainsTheCommandsForTheSelectedFixes()
    {
        var sub = Demo(DemoDataService.SubLegacy);
        var options = FixScriptService.Describe(sub, DemoDataService.Now);
        var script = FixScriptService.Generate(sub, options, DemoDataService.Now);

        Assert.Contains($"az account set --subscription \"{DemoDataService.SubLegacy}\"", script);
        Assert.Contains("az storage account update --name \"stlegacyfiles\" --resource-group \"rg-legacy\" --sku Standard_GRS", script);
        Assert.Contains("az sql failover-group create --name \"fg-sql-legacy\"", script);
        Assert.Contains("--add-db \"archive\"", script);
        Assert.Contains("az monitor activity-log alert create", script);
        Assert.Contains("#   vm-crm-app-01", script);

        var withoutStorage = options.Select(o => o.Key == FixScriptService.Storage ? o with { Enabled = false } : o).ToList();
        Assert.DoesNotContain("az storage account update", FixScriptService.Generate(sub, withoutStorage, DemoDataService.Now));

        var none = options.Select(o => o with { Enabled = false }).ToList();
        Assert.Contains("# No fix selected.", FixScriptService.Generate(sub, none, DemoDataService.Now));
    }

    [Fact]
    public void FixScriptCoversVaultsCosmosAndDrills()
    {
        var portal = Demo(DemoDataService.SubPortal);
        var script = FixScriptService.Generate(portal, FixScriptService.Describe(portal, DemoDataService.Now), DemoDataService.Now);
        Assert.Contains("az backup vault backup-properties set --name \"rsv-portal\" --resource-group \"rg-portal\" --cross-region-restore-flag true", script);
        Assert.Contains("vm-portal-batch-01  (vault rsv-portal, last drill 2026-04-07)", script);

        var data = Demo(DemoDataService.SubData);
        var dataScript = FixScriptService.Generate(data, FixScriptService.Describe(data, DemoDataService.Now), DemoDataService.Now);
        Assert.Contains("az cosmosdb update --name \"cosmos-telemetry\"", dataScript);
        Assert.Equal(2, dataScript.Split("az storage account update").Length - 1);
    }

    // ── Reports ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(DrReportType.Summary)]
    [InlineData(DrReportType.Detailed)]
    public void ReportsRenderInEveryFormat(DrReportType type)
    {
        var ctx = Context(Scan());

        var html = DrReportService.Html(ctx, type);
        Assert.Contains("Contoso Legacy Apps", html);
        Assert.Contains("Disaster Recovery", html);

        var markdown = DrReportService.Markdown(ctx, type);
        Assert.Contains("# ", markdown);
        Assert.Contains("| Contoso Production |", markdown);
        Assert.Contains("sample data", markdown);

        var docx = DrReportService.Docx(ctx, type);
        Assert.True(docx.Length > 2000);
        Assert.Equal((byte)'P', docx[0]); // a .docx is a zip archive
        Assert.Equal((byte)'K', docx[1]);
    }

    [Fact]
    public void DetailedReportCarriesTheEvidence()
    {
        // HTML rather than Markdown: the Markdown renderer escapes the hyphens in resource names.
        var markdown = DrReportService.Html(Context(Scan()), DrReportType.Detailed);
        Assert.Contains("Score breakdown per subscription", markdown);
        Assert.Contains("vm-adds-02", markdown);
        Assert.Contains("Critical", markdown);
        Assert.Contains("rsv-legacy", markdown);
        Assert.Contains("Contoso Sandbox", markdown); // listed as not graded
        Assert.Contains("Assessment limitations", markdown);
    }

    [Fact]
    public void ReportsHandleAMissingScan_AndFileNamesAreSafe()
    {
        var empty = new DrReportContext { CustomerName = "Contoso / Ltd (demo)", ScanDate = new DateTime(2026, 12, 14) };
        Assert.Contains("No scan data available", DrReportService.Markdown(empty, DrReportType.Summary));
        Assert.Contains("No scan data available", DrReportService.Markdown(empty, DrReportType.Detailed));
        Assert.Equal("ContosoLtddemo-DisasterRecovery-Summary-20261214.docx", DrReportService.FileName(empty, DrReportType.Summary));
        Assert.Equal("Azure-DisasterRecovery-Detailed-20261214.md", DrReportService.FileName(new DrReportContext { ScanDate = new DateTime(2026, 12, 14) }, DrReportType.Detailed, markdown: true));
    }
}
