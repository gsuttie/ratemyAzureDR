using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RateMyAzureDR.Components.Pages;
using RateMyAzureDR.Components.Shared;
using RateMyAzureDR.Services;
using RateMyAzureDR.Services.Azure;
using Xunit;

namespace RateMyAzureDR.Tests;

/// <summary>Rendering tests for the UI components, driven by the sample estate (no Azure).</summary>
public class ComponentTests : BunitContext
{
    /// <summary>An IAzureApi that must never be called: the demo mode keeps everything local.</summary>
    private sealed class ThrowingAzureApi : IAzureApi
    {
        public Task<List<JsonElement>> QueryResourceGraphAsync(string query, IReadOnlyCollection<string> subscriptionIds, string? tenantId, CancellationToken ct = default) => throw new InvalidOperationException("Azure must not be called in demo mode");
        public Task<List<JsonElement>> GetArmListAsync(string url, string? tenantId, CancellationToken ct = default) => throw new InvalidOperationException("Azure must not be called in demo mode");
        public Task<JsonElement> GetArmAsync(string url, string? tenantId, CancellationToken ct = default) => throw new InvalidOperationException("Azure must not be called in demo mode");
        public Task<JsonElement> PostArmQueryAsync(string url, object body, string? tenantId, CancellationToken ct = default) => throw new InvalidOperationException("Azure must not be called in demo mode");
    }

    private DrFlowService Flows { get; }

    public ComponentTests()
    {
        var credential = new global::Azure.Identity.AzureCliCredential();
        Services.AddSingleton<global::Azure.Core.TokenCredential>(credential);
        Services.AddSingleton<IAzureApi, ThrowingAzureApi>();
        Services.AddSingleton(new DrDiscoveryService(new ThrowingAzureApi(), NullLogger<DrDiscoveryService>.Instance));
        Services.AddScoped(_ => new AzureSubscriptionService(credential, NullLogger<AzureSubscriptionService>.Instance));
        Services.AddScoped<SessionState>();
        Services.AddScoped<DrFlowService>();
        JSInterop.Mode = JSRuntimeMode.Loose;

        Flows = Services.GetRequiredService<DrFlowService>();
        Flows.EnterDemoMode();
    }

    private async Task ScanAllAsync()
    {
        foreach (var s in DemoDataService.Subscriptions()) Flows.State.SelectedSubscriptionIds.Add(s.SubscriptionId);
        await Flows.ScanAsync();
    }

    [Fact]
    public void Home_ShowsTheScoringModelAndLegend()
    {
        var cut = Render<Home>();
        Assert.Contains("VM replication", cut.Markup);
        Assert.Contains("Data geo-replication", cut.Markup);
        Assert.Equal(6, cut.FindAll(".weight").Count);
        Assert.Equal(6, cut.FindAll(".legend-row").Count);
        Assert.Contains("Try with sample data", cut.Markup);
    }

    [Fact]
    public void ScopeStep_ListsSubscriptionsWithCountsAndHidesEmptyOnes()
    {
        var cut = Render<ScopeStep>();
        cut.WaitForAssertion(() => Assert.Equal(6, cut.FindAll(".sub-row").Count));
        Assert.Contains("Contoso Ltd (demo)", cut.Markup);
        Assert.Contains("Contoso Production", cut.Markup);
        Assert.Contains("5 compute · 5 data services · 2 vaults", cut.Markup);
        Assert.Contains("Show 1 subscription without workloads to assess", cut.Markup);
        Assert.DoesNotContain("Contoso Sandbox", cut.Markup);
        Assert.True(cut.Find("button.btn-primary").HasAttribute("disabled")); // nothing selected yet
    }

    [Fact]
    public void ScopeStep_SelectingSubscriptionsEnablesTheScan()
    {
        var cut = Render<ScopeStep>();
        cut.WaitForAssertion(() => Assert.Equal(6, cut.FindAll(".sub-row").Count));

        cut.FindAll(".sub-row input")[0].Change(true);
        Assert.Single(Flows.State.SelectedSubscriptionIds);
        Assert.Contains("Scan 1 subscription", cut.Find("button.btn-primary").TextContent);

        cut.FindAll("button.link").First(b => b.TextContent.Contains("Select all with workloads")).Click();
        Assert.Equal(6, Flows.State.SelectedSubscriptionIds.Count);
        Assert.Contains("Scan 6 subscriptions", cut.Find("button.btn-primary").TextContent);

        cut.FindAll("button.link").First(b => b.TextContent == "Clear").Click();
        Assert.Empty(Flows.State.SelectedSubscriptionIds);
    }

    [Fact]
    public async Task ScopeStep_ScanStoresTheResult()
    {
        Flows.State.SelectedSubscriptionIds.Add(DemoDataService.SubProd);
        var completed = false;
        var cut = Render<ScopeStep>(p => p.Add(x => x.OnScanCompleted, () => completed = true));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".sub-row")));

        await cut.Find("button.btn-primary").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.True(completed), TimeSpan.FromSeconds(5));
        Assert.Equal("A", Assert.Single(Flows.State.Scan!.Ratings).Grade);
    }

    [Fact]
    public async Task GradesStep_ShowsOverallGradeRatingsFindingsAndInventory()
    {
        await ScanAllAsync();
        var cut = Render<GradesStep>();

        Assert.Contains("UNACCEPTABLE", cut.Find(".overall-label").TextContent);
        Assert.Equal(6, cut.FindAll("article.rating").Count);
        Assert.Contains("Contoso Legacy Apps", cut.FindAll("article.rating")[0].TextContent); // weakest first, opened
        Assert.Single(cut.FindAll(".rating-detail"));
        Assert.Contains("Grade capped", cut.Markup);
        Assert.Contains("Not graded, nothing to assess: Contoso Sandbox", cut.Markup);
        Assert.NotEmpty(cut.FindAll(".findings li"));
        Assert.Equal(Flows.State.Scan!.AllResources.Count(), cut.FindAll("table.table tbody tr").Count);
    }

    [Fact]
    public async Task GradesStep_FiltersInventoryAndOpensFixes()
    {
        await ScanAllAsync();
        var cut = Render<GradesStep>();
        var all = cut.FindAll("table.table tbody tr").Count;

        cut.Find(".card-head .check input").Change(true);
        var gaps = cut.FindAll("table.table tbody tr").Count;
        Assert.InRange(gaps, 1, all - 1);

        cut.FindAll(".findings button.link")[0].Click();
        Assert.Single(cut.FindAll(".findings .fix"));
    }

    [Fact]
    public async Task GradesStep_OpensTheFixScriptAndTheReport()
    {
        await ScanAllAsync();
        var cut = Render<GradesStep>();

        cut.FindAll("button").First(b => b.TextContent.Contains("Fix script")).Click();
        Assert.Contains("az account set --subscription", cut.Find("pre.script").TextContent);
        Assert.Contains("Contoso Legacy Apps", cut.Find(".modal-head").TextContent);
        cut.Find(".modal-head button").Click();

        cut.FindAll("button").First(b => b.TextContent.Contains("Summary report")).Click();
        Assert.Contains("Executive overview", cut.Find(".report-preview").TextContent);
        cut.FindAll(".report-tabs .tab").First(b => b.TextContent == "Detailed").Click();
        Assert.Contains("Score breakdown per subscription", cut.Find(".report-preview").TextContent);
    }

    [Fact]
    public async Task AssessPage_FallsBackToScopeWithoutAScan()
    {
        var cut = Render<AssessPage>(p => p.Add(x => x.Step, "grades"));
        cut.WaitForAssertion(() => Assert.Contains("Choose what to scan", cut.Markup));

        await ScanAllAsync();
        var graded = Render<AssessPage>(p => p.Add(x => x.Step, "grades"));
        Assert.NotEmpty(graded.FindAll("article.rating"));
    }

    [Fact]
    public void LeavingDemoModeClearsTheState()
    {
        Flows.State.SelectedSubscriptionIds.Add(DemoDataService.SubProd);
        Flows.ExitDemoMode();
        Assert.False(Flows.State.DemoMode);
        Assert.Empty(Flows.State.SelectedSubscriptionIds);
        Assert.Null(Flows.State.Scan);
    }
}
