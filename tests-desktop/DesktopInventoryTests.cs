using System.Security.Cryptography;
using System.IO;
using XASweep.Core;
using Xunit;

namespace XASweep.Desktop.Tests;

public sealed class DesktopInventoryTests
{
    [Fact]
    public void RegistrationMetadataDoesNotInventSizeOrExposeUninstallCommands()
    {
        var record = new ApplicationRegistration("test", " Product ", null, null, "\"C:\\Example\"", null, "Fixture", true, false);
        var app = Assert.IsType<InstalledApplication>(DesktopInventory.FromRegistration(record));
        Assert.Equal("Product", app.Name);
        Assert.Null(app.EstimatedBytes);
        Assert.Equal("Unavailable", app.Publisher);
        Assert.Equal("Unavailable", app.Version);
        Assert.Equal(@"C:\Example", app.InstallLocation);
        Assert.True(app.UninstallAvailable);
        Assert.Null(DesktopInventory.FromRegistration(record with { Name = " " }));
        Assert.Equal(4096, DesktopInventory.FromRegistration(record with { EstimatedKilobytes = 4 })!.EstimatedBytes);
        Assert.Equal(4294967295L * 1024, DesktopInventory.FromRegistration(record with { EstimatedKilobytes = -1 })!.EstimatedBytes);
        Assert.Null(DesktopInventory.FromRegistration(record with { EstimatedKilobytes = long.MaxValue })!.EstimatedBytes);
        Assert.Null(DesktopInventory.FromRegistration(record with { EstimatedKilobytes = "4096" })!.EstimatedBytes);
        Assert.True(DesktopInventory.FromRegistration(record with { SystemComponent = true })!.SystemComponent);
    }

    [Fact]
    public void CpuUsesElapsedDeltaAndLogicalProcessorNormalization()
    {
        Assert.Equal(25, DesktopInventory.CalculateCpuPercent(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1), 4));
        Assert.Equal(100, DesktopInventory.CalculateCpuPercent(TimeSpan.Zero, TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(1), 4));
        Assert.Null(DesktopInventory.CalculateCpuPercent(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 4));
        Assert.Null(DesktopInventory.CalculateCpuPercent(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 4));
        Assert.Null(DesktopInventory.CalculateCpuPercent(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(1), 0));
    }

    [Fact]
    public async Task DesktopReviewCountsMetadataAndPreservesEveryFixtureByte()
    {
        var root = FixtureDirectory();
        var document = Path.Combine(root, "keep.md");
        var temporary = Path.Combine(root, "sample.tmp");
        var protectedDirectory = Path.Combine(root, "xapr");
        Directory.CreateDirectory(protectedDirectory);
        var configuration = Path.Combine(protectedDirectory, "private.bin");
        await File.WriteAllBytesAsync(document, [1, 2, 3]);
        await File.WriteAllBytesAsync(temporary, [4, 5]);
        await File.WriteAllBytesAsync(configuration, [6]);
        File.SetLastWriteTimeUtc(temporary, DateTime.UtcNow.AddDays(-60));
        var before = Inventory(root);
        var result = await new DesktopInventory().ReadLocationsAsync([new("Fixture", root, "Preserve", "No cleanup action")]);
        var location = Assert.Single(result.Items);
        Assert.True(result.Complete);
        Assert.Equal(3, location.Files);
        Assert.Equal(6, location.Bytes);
        Assert.Equal(1, location.OlderThan30Days);
        Assert.Equal(2, location.ProtectedFiles);
        Assert.Equal("Preserve", location.Classification);
        Assert.Equal(before, Inventory(root));
    }

    [Fact]
    public async Task EntryBudgetReturnsPartialCountsAndPreservesAllFiles()
    {
        var root = FixtureDirectory();
        for (var index = 0; index < 4; index++) await File.WriteAllTextAsync(Path.Combine(root, index + ".tmp"), "fixture");
        var before = Inventory(root);
        var result = await new DesktopInventory(new(MaximumFiles: 2)).ReadLocationsAsync([new("Fixture", root, "Review", "No action")]);
        Assert.False(result.Complete);
        Assert.Equal(2, Assert.Single(result.Items).Files);
        Assert.Contains(result.Warnings, warning => warning.Contains("partial", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(before, Inventory(root));
    }

    [Fact]
    public async Task FairEntrySlicesReserveTraversalForLaterLocations()
    {
        var first = FixtureDirectory();
        var second = FixtureDirectory();
        for (var index = 0; index < 4; index++) await File.WriteAllTextAsync(Path.Combine(first, index + ".tmp"), "first");
        await File.WriteAllTextAsync(Path.Combine(second, "keep.md"), "second");
        var firstBefore = Inventory(first);
        var secondBefore = Inventory(second);
        var result = await new DesktopInventory(new(MaximumFiles: 4)).ReadLocationsAsync([
            new("First", first, "Review", "No action"), new("Second", second, "Preserve", "No action")]);
        Assert.False(result.Complete);
        Assert.Equal(2, result.Items[0].Files);
        Assert.False(result.Items[0].Complete);
        Assert.Equal(1, result.Items[1].Files);
        Assert.Equal(6, result.Items[1].Bytes);
        Assert.True(result.Items[1].Complete);
        Assert.Equal(firstBefore, Inventory(first));
        Assert.Equal(secondBefore, Inventory(second));
    }

    [Fact]
    public async Task UnvisitedLocationUsesUnavailableCountsInsteadOfFalseZeros()
    {
        var first = FixtureDirectory();
        var second = FixtureDirectory();
        await File.WriteAllTextAsync(Path.Combine(first, "one.tmp"), "first");
        await File.WriteAllTextAsync(Path.Combine(second, "keep.md"), "not visited");
        var secondBefore = Inventory(second);
        var result = await new DesktopInventory(new(MaximumFiles: 1)).ReadLocationsAsync([
            new("First", first, "Review", "No action"), new("Second", second, "Preserve", "No action")]);
        Assert.Equal(1, result.Items[0].Files);
        var unvisited = result.Items[1];
        Assert.False(unvisited.Complete);
        Assert.Null(unvisited.Files);
        Assert.Null(unvisited.Bytes);
        Assert.Null(unvisited.OlderThan30Days);
        Assert.Null(unvisited.ProtectedFiles);
        Assert.Contains("Not visited", unvisited.Recommendation);
        Assert.Equal(secondBefore, Inventory(second));
    }

    [Fact]
    public async Task DepthBudgetMissingAndRemotePathsAreExplicitlyPartial()
    {
        var root = FixtureDirectory();
        var nested = Path.Combine(root, "one", "two");
        Directory.CreateDirectory(nested);
        await File.WriteAllTextAsync(Path.Combine(nested, "keep.md"), "preserve");
        var inventory = new DesktopInventory(new(MaximumDepth: 1));
        var result = await inventory.ReadLocationsAsync([new("Fixture", root, "Preserve", "No action"), new("Missing", Path.Combine(root, "missing"), "Preserve", "No action")]);
        Assert.False(result.Complete);
        Assert.All(result.Items, item => Assert.False(item.Complete));
        Assert.Null(result.Items[0].Files); // Deeper content was excluded; this is not a verified empty folder.
        Assert.Null(result.Items[0].Bytes);
        Assert.Null(result.Items[1].Files);
        if (OperatingSystem.IsWindows())
        {
            var remote = await inventory.ReadLocationsAsync([new("Remote", @"\\example.invalid\share", "Preserve", "No action")]);
            Assert.Null(Assert.Single(remote.Items).Bytes);
            Assert.False(remote.Complete);
        }
        Assert.True(File.Exists(Path.Combine(nested, "keep.md")));
    }

    [Fact]
    public async Task DuplicateRootsAreNotCountedTwiceAndPrecancelDoesNoTraversal()
    {
        var root = FixtureDirectory();
        var target = new DesktopReviewTarget("Fixture", root, "Preserve", "No action");
        var inventory = new DesktopInventory();
        Assert.Single((await inventory.ReadLocationsAsync([target, target with { Path = root + Path.DirectorySeparatorChar }])).Items);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inventory.ReadLocationsAsync([target], cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inventory.ReadApplicationsAsync(cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inventory.ReadProcessesAsync(cancellation.Token));
    }

    [Fact]
    public async Task ProcessSnapshotIncludesCurrentProcessAndHasBoundedCpu()
    {
        var result = await new DesktopInventory(new(CpuSampleMilliseconds: 100)).ReadProcessesAsync();
        var current = Assert.Single(result.Items, item => item.ProcessId == Environment.ProcessId);
        Assert.NotEmpty(current.Name);
        Assert.True(current.WorkingSetBytes > 0);
        Assert.All(result.Items.Where(item => item.CpuPercent.HasValue), item => Assert.InRange(item.CpuPercent!.Value, 0, 100));
        Assert.Contains(result.Warnings, warning => warning.Contains("sampled", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ExpiredCpuBudgetRetainsAlreadyObservedProcessesWithUnavailableCpu()
    {
        var result = await new DesktopInventory(new(MaximumSeconds: 1, CpuSampleMilliseconds: 1100)).ReadProcessesAsync();
        Assert.False(result.Complete);
        Assert.NotEmpty(result.Items);
        Assert.All(result.Items, process => Assert.Null(process.CpuPercent));
        Assert.All(result.Items, process => Assert.Contains("initial metadata retained", process.Status));
    }

    [Fact]
    public void InvalidBudgetsAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DesktopInventory(new(MaximumFiles: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DesktopInventory(new(MaximumSeconds: 1000)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DesktopInventory(new(CpuSampleMilliseconds: 1)));
    }

    // Generated fixtures are retained intentionally. This suite never deletes files or controls another process.
    private static string FixtureDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "XASweep-DesktopReadOnlyFixtures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string[] Inventory(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
        .Select(path => Path.GetRelativePath(root, path) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) + ":" + File.GetLastWriteTimeUtc(path).Ticks).ToArray();
}
