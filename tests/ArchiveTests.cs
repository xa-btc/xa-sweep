using System.IO;
using System.IO.Compression;
using XASweep.Core;
using Xunit;

namespace XASweep.Tests;

public sealed class ArchiveTests
{
    private static string Zip(Fixture fixture, string name, string text, int year)
    {
        var path = Path.Combine(fixture.Root, name);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("payload/module.dll"); entry.LastWriteTime = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var writer = new StreamWriter(entry.Open()); writer.Write(text);
        }
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-30));
        return path;
    }

    [Fact]
    public void MatchingZipInventoryIsReviewOnlyWhenContainerBytesDiffer()
    {
        using var f = new Fixture();
        var first = Zip(f, "release-a.zip", "same payload", 2024);
        var second = Zip(f, "release-b.zip", "same payload", 2025);
        Assert.NotEqual(ProjectScanner.Hash(first), ProjectScanner.Hash(second));
        Assert.Equal(ArchiveInspector.InventoryFingerprint(first), ArchiveInspector.InventoryFingerprint(second));
        var finding = Assert.Single(f.Scan().Findings, x => x.Kind == "Matching ZIP inventory");
        Assert.False(finding.CanRecycle); Assert.Contains("metadata evidence only", finding.Reason);
        Assert.Equal(2, Directory.GetFiles(f.Root, "*.zip").Length);
    }

    [Fact]
    public void ChangedPayloadAndMalformedArchivesDoNotMatch()
    {
        using var f = new Fixture();
        var first = Zip(f, "one.zip", "same size one", 2024);
        var second = Zip(f, "two.zip", "same size two", 2024);
        Assert.NotEqual(ArchiveInspector.InventoryFingerprint(first), ArchiveInspector.InventoryFingerprint(second));
        f.Add("broken.zip", "not a zip");
        var report = f.Scan();
        Assert.DoesNotContain(report.Findings, x => x.Kind == "Matching ZIP inventory");
        Assert.Contains(report.Warnings, x => x.Contains("ZIP review skipped"));
        Assert.False(report.Complete);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("metadata-size")]
    [InlineData("zip64")]
    [InlineData("entry-bounds")]
    [InlineData("trailing")]
    public void CentralDirectoryPreflightRejectsUnsupportedOrInconsistentMetadata(string defect)
    {
        using var fixture = new Fixture();
        var path = Zip(fixture, "original.zip", "preserved original archive", 2025);
        var bytes = File.ReadAllBytes(path);
        var end = bytes.Length - 22;
        if (defect == "count")
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(end + 8, 2), 2);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(end + 10, 2), 2);
        }
        else if (defect == "metadata-size") System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(end + 12, 4), 16 * 1024 * 1024 + 1);
        else if (defect == "zip64") System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(end + 10, 2), ushort.MaxValue);
        else if (defect == "entry-bounds")
        {
            var start = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(end + 16, 4));
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(start + 28, 2), ushort.MaxValue);
        }
        else bytes = [.. bytes, 0x01];
        var malformed = Path.Combine(fixture.Root, "malformed.zip");
        File.WriteAllBytes(malformed, bytes);
        var error = Record.Exception(() => ArchiveInspector.InventoryFingerprint(malformed));
        Assert.True(error is IOException or InvalidDataException, error?.ToString() ?? "Malformed ZIP unexpectedly accepted.");
        Assert.NotEmpty(ArchiveInspector.InventoryFingerprint(path));
    }

    [Fact]
    public void ArchiveCancellationHappensBeforeOpeningAnyFile()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => ArchiveInspector.InventoryFingerprint("nonexistent.zip", cancellation.Token));
    }
}
