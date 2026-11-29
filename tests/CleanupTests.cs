using System.IO;
using XASweep.Core;
using Xunit;

namespace XASweep.Tests;

public sealed class FakeRecycler : IRecycler
{
    public List<string> Paths { get; } = [];
    public void Recycle(string path) => Paths.Add(path);
}

public sealed class CleanupTests
{
    [Fact]
    public void HistoricalPositiveFindingCannotCreateAPlanOrModifyFiles()
    {
        using var fixture = new Fixture();
        var file = fixture.Add("backups/keep.cs", "all original fixture bytes retained");
        var now = DateTime.UtcNow;
        var report = new ScanReport(fixture.Root, now, now, 1, 1, true, [], [], [new(file, 1, "Exact duplicate", "Historical finding", true, file, "hash", now)], [], []);
        var recycler = new FakeRecycler();
        var audit = Path.Combine(fixture.Root, "activity");
        var service = new CleanupService(recycler, audit);
        Assert.Throws<NotSupportedException>(() => service.Prepare(report, [file]));
        Assert.Empty(recycler.Paths);
        Assert.False(Directory.Exists(audit));
        Assert.Equal("all original fixture bytes retained", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(true, true, "RECYCLE 1")]
    [InlineData(false, false, "")]
    public void ForgedPlansAndConfirmationsCannotInvokeARecycler(bool reviewed, bool understood, string phrase)
    {
        using var fixture = new Fixture();
        var file = fixture.Add("keep.bin", "retained");
        var recycler = new FakeRecycler();
        var audit = Path.Combine(fixture.Root, "activity");
        var plan = new CleanupPlan("test", fixture.Root, DateTime.UtcNow, [new(file, 8, DateTime.UtcNow, "hash", "Exact duplicate", null)]);
        var service = new CleanupService(recycler, audit);
        Assert.Throws<NotSupportedException>(() => service.Execute(plan, reviewed, understood, phrase));
        Assert.Empty(recycler.Paths);
        Assert.False(Directory.Exists(audit));
        Assert.Equal("retained", File.ReadAllText(file));
    }

    [Fact]
    public void CancelledExecutionAndLegacyHelpersRemainDisabled()
    {
        using var fixture = new Fixture();
        var file = fixture.Add("keep.bin", "unchanged");
        var recycler = new FakeRecycler();
        var item = new CleanupItem(file, 9, DateTime.UtcNow, "hash", "Exact duplicate", null);
        var plan = new CleanupPlan("test", fixture.Root, DateTime.UtcNow, [item]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<NotSupportedException>(() => new CleanupService(recycler, fixture.Root).Execute(plan, true, true, plan.Phrase, cancellation.Token));
        Assert.Throws<NotSupportedException>(() => CleanupService.Validate(fixture.Root, item));
        using var log = new FileStream(Path.Combine(fixture.Root, "retained-empty-audit-fixture"), FileMode.CreateNew, FileAccess.Write);
        Assert.Throws<NotSupportedException>(() => CleanupService.WriteAudit(log, new { operation = "forbidden" }));
        Assert.Equal(0, log.Length);
        Assert.Empty(recycler.Paths);
        Assert.Equal("unchanged", File.ReadAllText(file));
    }

    [Fact(Skip = "No native recycle operation is permitted in the read-only release candidate.")]
    public void NativeShellRecycleHasAWindowsRecoveryReceipt() => throw new NotSupportedException("Historical destructive integration fixture is retired.");
}
