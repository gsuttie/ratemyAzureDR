using RateMyAzureDR.Models;
using RateMyAzureDR.Services;
using Xunit;

namespace RateMyAzureDR.Tests;

public class DrRatingServiceTests
{
    private static readonly DateTimeOffset Now = DemoDataService.Now;

    private static DrSubscription Demo(string id) => DemoDataService.Estate().Single(s => s.SubscriptionId == id);
    private static DrRating Rate(DrSubscription s) => DrRatingService.RateSubscription(s, Now);

    [Theory]
    [InlineData(100, "A")]
    [InlineData(90, "A")]
    [InlineData(89, "B")]
    [InlineData(75, "B")]
    [InlineData(74, "C")]
    [InlineData(60, "C")]
    [InlineData(59, "D")]
    [InlineData(45, "D")]
    [InlineData(44, "E")]
    [InlineData(30, "E")]
    [InlineData(29, "F")]
    [InlineData(0, "F")]
    public void GradeBands(int score, string grade) => Assert.Equal(grade, DrRatingService.GradeForScore(score));

    [Fact]
    public void CategoryWeightsSumTo100() =>
        Assert.Equal(100, DrRatingService.ReplicationPts + DrRatingService.DataPts + DrRatingService.ZonePts +
                          DrRatingService.BackupPts + DrRatingService.DrillPts + DrRatingService.RoutingPts);

    [Fact]
    public void PerfectSubscriptionScores100WithNothingToImprove()
    {
        var r = Rate(Demo(DemoDataService.SubProd));
        Assert.Equal(100, r.Score);
        Assert.Equal("A", r.Grade);
        Assert.Null(r.CapReason);
        Assert.Empty(r.Improvements);
        Assert.Equal(6, r.Categories.Count);
        Assert.All(r.Categories, c => Assert.Equal(c.Possible, c.Earned));
    }

    [Theory]
    [InlineData(DemoDataService.SubProd, "A")]
    [InlineData(DemoDataService.SubPortal, "B")]
    [InlineData(DemoDataService.SubShared, "C")]
    [InlineData(DemoDataService.SubData, "D")]
    [InlineData(DemoDataService.SubDevTest, "E")]
    [InlineData(DemoDataService.SubLegacy, "F")]
    public void SampleEstateCoversEveryGrade(string subscriptionId, string grade) =>
        Assert.Equal(grade, Rate(Demo(subscriptionId)).Grade);

    [Fact]
    public void CriticalReplicationHealthCapsAtC_AndFixingItLiftsTheCap()
    {
        var r = Rate(Demo(DemoDataService.SubShared));
        Assert.Equal("B", DrRatingService.GradeForScore(r.Score));
        Assert.Equal("C", r.Grade);
        Assert.Contains("critical", r.CapReason);
        var fix = r.Improvements.Single(i => i.Action.Contains("critical replication health"));
        Assert.Equal("B", fix.ResultingGrade);
    }

    [Fact]
    public void NothingAbleToFailOverCapsAtD()
    {
        var s = new DrSubscription
        {
            SubscriptionId = "s", Name = "s", ServiceHealthAlert = true,
            Resources =
            [
                new DrResource { Name = "st", Kind = DrResourceKind.StorageAccount, ZoneResilient = true, RegionProtected = false },
            ],
            Routing = [new DrRoutingProfile { Name = "afd", Type = "Front Door" }]
        };
        var r = Rate(s);
        Assert.Equal(75, r.Score); // 25 + 0 + 15 + 15 + 10 + 10
        Assert.Equal("D", r.Grade);
        Assert.Contains("fail over", r.CapReason);
        Assert.Equal("A", r.Improvements.Single().ResultingGrade);
    }

    [Fact]
    public void ReplicationNeverDrilledCapsAtB()
    {
        var s = Demo(DemoDataService.SubProd);
        foreach (var vm in s.VirtualMachines) vm.LastTestFailover = null;
        var r = Rate(s);
        Assert.Equal(94, r.Score);
        Assert.Equal("B", r.Grade);
        Assert.Contains("test failover", r.CapReason);
        Assert.Equal("A", r.Improvements.Single().ResultingGrade);
    }

    [Fact]
    public void OldDrillLosesPointsWithoutACap()
    {
        var s = Demo(DemoDataService.SubProd);
        foreach (var vm in s.VirtualMachines) vm.LastTestFailover = Now.AddDays(-200);
        var r = Rate(s);
        Assert.Equal(94, r.Score);
        Assert.Equal("A", r.Grade);
    }

    [Fact]
    public void AllVaultsLocallyRedundantCapsAtB()
    {
        var s = Demo(DemoDataService.SubProd);
        foreach (var v in s.Vaults) v.StorageRedundancy = "LocallyRedundant";
        var r = Rate(s);
        Assert.Equal(91, r.Score);
        Assert.Equal("B", r.Grade);
        Assert.Contains("locally redundant", r.CapReason);
    }

    [Fact]
    public void UnknownSettingsScoreHalfAndNeverCap()
    {
        var s = new DrSubscription
        {
            SubscriptionId = "s", Name = "s", ServiceHealthAlert = null,
            Resources = [new DrResource { Name = "mi", Kind = DrResourceKind.SqlManagedInstance, ZoneResilient = null, RegionProtected = null }],
            Vaults = [new DrVault { Name = "v", StorageRedundancy = "", CrossRegionRestore = null, RecoveryPlanCount = null }]
        };
        var r = Rate(s);
        Assert.Null(r.CapReason);
        Assert.Equal(DrRatingService.Share(25, .5), r.Categories.Single(c => c.Name == DrRatingService.DataCategory).Earned);
        Assert.Equal(DrRatingService.Share(15, .5), r.Categories.Single(c => c.Name == DrRatingService.ZoneCategory).Earned);
        Assert.Equal(DrRatingService.Share(9, .5) + 3, r.Categories.Single(c => c.Name == DrRatingService.BackupCategory).Earned);
    }

    [Fact]
    public void PartialSharesNeverRoundToZeroOrFull()
    {
        Assert.Equal(1, DrRatingService.Share(25, 0.001));
        Assert.Equal(24, DrRatingService.Share(25, 0.999));
        Assert.Equal(0, DrRatingService.Share(25, 0));
        Assert.Equal(25, DrRatingService.Share(25, 1));
    }

    [Fact]
    public void ImprovementsAreOrderedByGainAndScoresStayInRange()
    {
        foreach (var s in DemoDataService.Estate().Where(s => !s.IsEmpty))
        {
            var r = Rate(s);
            Assert.InRange(r.Score, 0, 100);
            Assert.Equal(r.Score, r.Categories.Sum(c => c.Earned));
            Assert.Equal(r.Improvements.OrderByDescending(i => i.PointsGained).Select(i => i.Action), r.Improvements.Select(i => i.Action));
            Assert.All(r.Improvements, i => Assert.True(i.PointsGained > 0));
        }
    }

    [Fact]
    public void EmptySubscriptionsAreNotRated_AndTheWeakestSetsTheOverallGrade()
    {
        var scan = DemoDataService.Scan(DemoDataService.Subscriptions().Select(s => s.SubscriptionId).ToList());
        Assert.Equal(6, scan.Ratings.Count);
        Assert.Equal("Contoso Sandbox", Assert.Single(scan.Unrated).Name);
        Assert.Equal("Contoso Legacy Apps", DrRatingService.Worst(scan.Ratings)!.TargetName);
    }
}
