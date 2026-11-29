using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using XASweep.Core;
using Xunit;

namespace XASweep.Tests;

public sealed class StorageScannerTests
{
    [Fact]
    public void MetadataScanAggregatesNestedDirectoriesAndBoundsFileDetailWithoutReadingContents()
    {
        using var fixture = new StorageFixture();
        var small = fixture.Add("tiny.bin", 3);
        fixture.Add("medium.bin", 40);
        var biggest = fixture.Add("big.bin", 1000);
        fixture.Add("child/leaf.bin", 200);
        fixture.Add("child/deep/data.bin", 500);
        Directory.CreateDirectory(Path.Combine(fixture.Root, "empty"));
        var before = Snapshot(fixture.Root);
        StorageScanReport report;
        // Directory metadata remains readable while content opens are denied.
        using (var held = new FileStream(biggest, FileMode.Open, FileAccess.Read, FileShare.None))
            report = new StorageScanner().Scan(fixture.Root, new(MaxFilesPerDirectory: 2, MaxLargestFiles: 3));
        Assert.True(report.Complete);
        Assert.False(report.Cancelled);
        Assert.False(report.LimitReached);
        Assert.Equal(1743, report.LogicalBytes);
        Assert.Equal(5, report.FileCount);
        Assert.Equal(4, report.DirectoryCount);
        var root = Assert.Single(report.Directories, directory => directory.ParentPath == null);
        Assert.Equal(1743, root.Bytes);
        Assert.Equal(5, root.FileCount);
        Assert.Equal(3, root.DirectoryCount);
        Assert.Equal(1043, root.DirectFileBytes);
        Assert.Equal(3, root.DirectFileCount);
        Assert.Equal(new long[] { 1000, 40 }, root.LargestFiles.Select(file => file.Bytes));
        Assert.Equal(3, root.OtherFileBytes);
        Assert.Equal(1, root.OtherFileCount);
        var child = Assert.Single(report.Directories, directory => directory.Name == "child");
        Assert.Equal(fixture.Root, child.ParentPath);
        Assert.Equal(700, child.Bytes);
        Assert.Equal(200, child.DirectFileBytes);
        Assert.Equal(2, child.FileCount);
        Assert.Equal(1, child.DirectoryCount);
        Assert.Equal(0, Assert.Single(report.Directories, directory => directory.Name == "empty").Bytes);
        Assert.Equal(new long[] { 1000, 500, 200 }, report.LargestFiles.Select(file => file.Bytes));
        Assert.DoesNotContain(report.LargestFiles, file => file.Path == small);
        Assert.True(report.FileDetailsTruncated);
        Assert.Equal(before, Snapshot(fixture.Root));
        Assert.NotNull(report.Drive);
        Assert.True(report.Drive.TotalBytes > 0);
        Assert.Equal(report.Drive.TotalBytes - report.Drive.FreeBytes, report.Drive.UsedBytes);
    }

    [Fact]
    public void GlobalFileDetailBudgetStillPreservesExactDirectoryTotals()
    {
        using var fixture = new StorageFixture();
        for (var i = 0; i < 12; i++) fixture.Add($"folder-{i}/file.bin", 10 + i);
        var report = new StorageScanner().Scan(fixture.Root, new(MaxFilesPerDirectory: 4, MaxLargestFiles: 2, MaxRetainedFileDetails: 3));
        Assert.True(report.Complete);
        Assert.True(report.FileDetailsTruncated);
        Assert.Equal(12, report.FileCount);
        Assert.Equal(186, report.LogicalBytes);
        Assert.Equal(3, report.Directories.Sum(directory => directory.LargestFiles.Count));
        Assert.Equal(9, report.Directories.Sum(directory => directory.OtherFileCount));
        Assert.Equal(new long[] { 21, 20 }, report.LargestFiles.Select(file => file.Bytes));
        Assert.All(report.Directories, directory => Assert.Equal(directory.DirectFileBytes, directory.OtherFileBytes + directory.LargestFiles.Sum(file => file.Bytes)));
    }

    [Fact]
    public void FileAndDirectoryLimitsReturnExplicitPartialInventories()
    {
        using var fixture = new StorageFixture();
        for (var i = 0; i < 5; i++) fixture.Add($"file-{i}.bin", 20);
        var fileLimited = new StorageScanner().Scan(fixture.Root, new(MaxFiles: 2));
        Assert.False(fileLimited.Complete);
        Assert.True(fileLimited.LimitReached);
        Assert.Equal(2, fileLimited.FileCount);
        Assert.Equal(40, fileLimited.LogicalBytes);
        Assert.Contains(fileLimited.Warnings, warning => warning.Contains("File inventory limit", StringComparison.Ordinal));
        fixture.Add("child/a.bin", 10);
        fixture.Add("child/deep/b.bin", 10);
        var directoryLimited = new StorageScanner().Scan(fixture.Root, new(MaxDirectories: 1));
        Assert.False(directoryLimited.Complete);
        Assert.True(directoryLimited.LimitReached);
        Assert.Single(directoryLimited.Directories);
        Assert.Contains(directoryLimited.Warnings, warning => warning.Contains("Directory inventory limit", StringComparison.Ordinal));
    }

    [Fact]
    public void CancellationReturnsPartialReportWithoutThrowingOrChangingFiles()
    {
        using var fixture = new StorageFixture();
        fixture.Add("keep.txt", 50);
        using var cancellation = new CancellationTokenSource();
        var report = new StorageScanner().Scan(fixture.Root, progress: new InlineProgress(_ => cancellation.Cancel()), cancellation: cancellation.Token);
        Assert.True(report.Cancelled);
        Assert.False(report.Complete);
        Assert.False(report.LimitReached);
        Assert.Equal(0, report.FileCount);
        Assert.Single(report.Directories);
        Assert.True(File.Exists(Path.Combine(fixture.Root, "keep.txt")));
    }

    [Fact]
    public void ReparseDirectoriesAreExcludedAndWarningsAreBounded()
    {
        using var fixture = new StorageFixture();
        var target = Path.Combine(fixture.Root, "target");
        fixture.Add("target/unique.txt", 80);
        var links = Enumerable.Range(0, 4).Select(i => Path.Combine(fixture.Root, "link-" + i)).ToArray();
        foreach (var link in links) CreateJunction(link, target);
        try
        {
            var report = new StorageScanner().Scan(fixture.Root, new(MaxWarnings: 2));
            Assert.False(report.Complete);
            Assert.Equal(1, report.FileCount);
            Assert.Equal(80, report.LogicalBytes);
            Assert.Equal(4, report.SkippedDirectories);
            Assert.Equal(2, report.Warnings.Count);
            Assert.Equal(2, report.SuppressedWarnings);
            Assert.DoesNotContain(report.Directories, directory => links.Contains(directory.Path));
            Assert.Throws<IOException>(() => new StorageScanner().Scan(links[0]));
        }
        finally { /* Retain generated junctions and their target. */ }
    }

    [Fact]
    public void AccessDeniedDirectoryPreservesReadableTotalsAndMarksPartial()
    {
        using var fixture = new StorageFixture();
        fixture.Add("readable.bin", 7);
        fixture.Add("denied/hidden.bin", 200);
        var directory = new DirectoryInfo(Path.Combine(fixture.Root, "denied"));
        var original = directory.GetAccessControl();
        var restricted = directory.GetAccessControl();
        using var identity = WindowsIdentity.GetCurrent();
        restricted.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
        directory.SetAccessControl(restricted);
        try
        {
            var report = new StorageScanner().Scan(fixture.Root);
            Assert.False(report.Complete);
            Assert.Equal(7, report.LogicalBytes);
            Assert.Equal(1, report.FileCount);
            Assert.Equal(1, report.SkippedDirectories);
            Assert.Contains(report.Warnings, warning => warning.Contains(directory.FullName, StringComparison.Ordinal));
        }
        finally
        {
            var restore = new DirectorySecurity();
            restore.SetSecurityDescriptorSddlForm(original.GetSecurityDescriptorSddlForm(AccessControlSections.Access), AccessControlSections.Access);
            directory.SetAccessControl(restore);
        }
    }

    [Fact]
    public void ProjectAdapterBuildsHierarchyWithoutRequiringAnyExistingPaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "XA-Sweep-nonexistent-report-" + Guid.NewGuid().ToString("N"));
        Assert.False(Directory.Exists(root));
        var now = DateTime.UtcNow;
        var report = new ScanReport(root, now.AddSeconds(-1), now, 513, 3, true, [], [
            new(Path.Combine(root, "root.txt"), "root.txt", 3, now, "Documents", "Unknown"),
            new(Path.Combine(root, "a", "b", "large.bin"), "a/b/large.bin", 500, now, "Other", "Unknown"),
            new(Path.Combine(root, "a", "small.bin"), "a/small.bin", 10, now, "Other", "Unknown")
        ], [], [], []);
        var storage = StorageScanner.FromProjectReport(report);
        Assert.True(storage.Complete);
        Assert.Null(storage.Drive);
        Assert.Equal(report.StartedUtc, storage.StartedUtc);
        Assert.Equal(report.FinishedUtc, storage.FinishedUtc);
        Assert.Equal(513, storage.LogicalBytes);
        Assert.Equal(3, storage.FileCount);
        Assert.Equal(3, storage.DirectoryCount);
        Assert.Equal(510, Assert.Single(storage.Directories, directory => directory.Name == "a").Bytes);
        Assert.Equal(500, storage.LargestFiles[0].Bytes);
        Assert.False(Directory.Exists(root));
        var partial = StorageScanner.FromProjectReport(report with { Complete = false, Warnings = ["Access denied in original report."] });
        Assert.False(partial.Complete);
        Assert.All(partial.Directories, directory => Assert.False(directory.Complete));
        Assert.Contains("Access denied in original report.", partial.Warnings);
    }

    [Fact]
    public void ProjectAdapterRejectsOutsideRootEntriesAndKeepsOtherTotals()
    {
        var root = Path.Combine(Path.GetTempPath(), "XA-Sweep-report-" + Guid.NewGuid().ToString("N"));
        var now = DateTime.UtcNow;
        var report = new ScanReport(root, now, now, 22, 2, true, [], [
            new(Path.Combine(root, "inside.bin"), "inside.bin", 5, now, "Other", "Unknown"),
            new(Path.Combine(root + "-outside", "outside.bin"), "../outside.bin", 17, now, "Other", "Unknown")
        ], [], [], []);
        var storage = StorageScanner.FromProjectReport(report);
        Assert.False(storage.Complete);
        Assert.Equal(5, storage.LogicalBytes);
        Assert.Equal(1, storage.SkippedFiles);
        Assert.Contains(storage.Warnings, warning => warning.Contains("outside its root", StringComparison.Ordinal));
    }

    [Fact]
    public void RootValidationKeepsProjectCleanupGuardSeparateAndAllowsCancelledFixedDriveInventory()
    {
        var drive = Assert.Single(StorageScanner.GetDrives(), item => item.RootPath.Equals(Path.GetPathRoot(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Fixed", drive.DriveType);
        Assert.True(drive.IsReady);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        // A cancelled call validates the fixed-drive root without enumerating it.
        var report = new StorageScanner().Scan(drive.RootPath, cancellation: cancellation.Token);
        Assert.True(report.Cancelled);
        Assert.Equal(0, report.FileCount);
        Assert.Throws<IOException>(() => PathSafety.Root(drive.RootPath));
        Assert.Throws<IOException>(() => new StorageScanner().Scan("relative"));
        Assert.Throws<IOException>(() => new StorageScanner().Scan("\\\\localhost\\C$"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StorageScanner().Scan(Path.GetTempPath(), new(MaxFiles: 0)));
    }

    private static string[] Snapshot(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase).Select(path => path + "|" + new FileInfo(path).Length + "|" + File.GetLastWriteTimeUtc(path).Ticks).ToArray();

    [Fact]
    public void AdapterCountsDuplicatePathsOnceAndRejectsInvalidAggregateSizes()
    {
        var root = Path.Combine(Path.GetTempPath(), "XASweep-synthetic-" + Guid.NewGuid().ToString("N"));
        var now = DateTime.UtcNow;
        var file = new FileEntry(Path.Combine(root, "keep.bin"), "keep.bin", 7, now, "Other", "Unknown");
        var report = new ScanReport(root, now, now, 14, 2, true, [], [file, file], [], [], []);
        var deduplicated = StorageScanner.FromProjectReport(report);
        Assert.False(deduplicated.Complete);
        Assert.Equal(7, deduplicated.LogicalBytes);
        Assert.Equal(1, deduplicated.FileCount);
        Assert.Contains(deduplicated.Warnings, warning => warning.Contains("counted once", StringComparison.Ordinal));
        var invalid = StorageScanner.FromProjectReport(report with { Files = [file with { Bytes = -1 }] });
        Assert.False(invalid.Complete);
        Assert.Equal(1, invalid.SkippedFiles);
        Assert.Equal(0, invalid.FileCount);
        var overflow = StorageScanner.FromProjectReport(report with { Files = [file with { Bytes = long.MaxValue }, file with { Path = Path.Combine(root, "extra.bin"), Bytes = 1 }] });
        Assert.False(overflow.Complete);
        Assert.Equal(long.MaxValue, overflow.LogicalBytes);
        Assert.Equal(1, overflow.SkippedFiles);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void AdapterCancellationCannotPublishAPartiallyConvertedHierarchy()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var now = DateTime.UtcNow;
        var report = new ScanReport(Path.GetTempPath(), now, now, 0, 0, true, [], [], [], [], []);
        Assert.Throws<OperationCanceledException>(() => StorageScanner.FromProjectReport(report, cancellation.Token));
    }

    private static void CreateJunction(string path, string target)
    {
        using var process = new Process { StartInfo = new("powershell") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
        foreach (var argument in new[] { "-NoProfile", "-Command", "$null = New-Item -ItemType Junction -Path '" + path.Replace("'", "''", StringComparison.Ordinal) + "' -Target '" + target.Replace("'", "''", StringComparison.Ordinal) + "'" }) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        Assert.True(process.WaitForExit(10000));
        Assert.Equal(0, process.ExitCode);
    }

    private sealed class InlineProgress(Action<StorageScanProgress> action) : IProgress<StorageScanProgress>
    {
        public void Report(StorageScanProgress value) => action(value);
    }
}

internal sealed class StorageFixture : IDisposable
{
    internal string Root { get; } = Path.Combine(Path.GetTempPath(), "XASweep-storage-test-" + Guid.NewGuid().ToString("N"));
    internal StorageFixture() => Directory.CreateDirectory(Root);
    internal string Add(string relative, int size)
    {
        var path = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }
    public void Dispose()
    {
        var full = Path.GetFullPath(Root);
        if (Path.GetDirectoryName(full) != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) || !Path.GetFileName(full).StartsWith("XASweep-storage-test-", StringComparison.Ordinal)) throw new IOException("Unexpected storage fixture root.");
        // Retained non-destructive fixture: preserve all generated bytes and links.
    }
}
