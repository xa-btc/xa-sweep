using System.IO;
using System.Diagnostics;
using System.Text.Json;
using XASweep.Core;
using Xunit;

namespace XASweep.Tests;

public sealed class ProjectCatalogTests
{
    [Fact]
    public async Task RepeatedImportsUpdateStableIdsAndPreserveManualEntriesAndUnavailableRoots()
    {
        using var fixture = new CatalogFixture();
        var source = new TestProjectSource([
            new(27, "Website", fixture.Root, false),
            new(28, "Missing", Path.Combine(fixture.Root, "missing"), false),
            new(29, "No configured folder", null, true),
            new(30, "Relative folder", "relative/folder", false)
        ]);
        var catalog = new ProjectCatalogService(fixture.Data, source);
        var manualPath = Path.Combine(fixture.Root, "manual");
        Directory.CreateDirectory(manualPath);
        var manual = catalog.AddManual("Manual project", manualPath);
        Assert.Equal(manual.Id, catalog.AddManual("Manual again", manualPath + Path.DirectorySeparatorChar).Id);
        var imported = await catalog.ImportDevHubAsync();
        Assert.Equal(5, imported.Count);
        Assert.Equal("Available", Assert.Single(imported, project => project.DevHubId == 27).Availability);
        Assert.Equal("Missing", Assert.Single(imported, project => project.DevHubId == 28).Availability);
        Assert.Equal("Unconfigured", Assert.Single(imported, project => project.DevHubId == 29).Availability);
        Assert.Equal("InvalidPath", Assert.Single(imported, project => project.DevHubId == 30).Availability);
        Assert.True(Assert.Single(imported, project => project.DevHubId == 29).Archived);
        var originalBytes = File.ReadAllBytes(catalog.CatalogPath);
        await catalog.ImportDevHubAsync();
        Assert.Equal(originalBytes, File.ReadAllBytes(catalog.CatalogPath));
        source.Projects = [new(27, "Renamed website", fixture.Root, true)];
        imported = await catalog.ImportDevHubAsync();
        Assert.Equal(5, imported.Count);
        Assert.Equal("Renamed website", Assert.Single(imported, project => project.Id == "devhub:27").Name);
        Assert.Equal(manual, Assert.Single(imported, project => project.Id == manual.Id));
        Assert.Equal(imported, new ProjectCatalogService(fixture.Data, new ThrowingProjectSource()).Load());
        Assert.Empty(Directory.EnumerateFiles(fixture.Data, "*.tmp"));
    }

    [Fact]
    public async Task FailedAndDuplicateImportsLeaveSavedCatalogByteIdentical()
    {
        using var fixture = new CatalogFixture();
        var catalog = new ProjectCatalogService(fixture.Data, new ThrowingProjectSource());
        catalog.AddManual("Keep me", fixture.Root);
        var prior = File.ReadAllBytes(catalog.CatalogPath);
        await Assert.ThrowsAsync<IOException>(() => catalog.ImportDevHubAsync());
        Assert.Equal(prior, File.ReadAllBytes(catalog.CatalogPath));
        var duplicates = new TestProjectSource([new(1, "One", null, false), new(1, "Duplicate", null, false)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => new ProjectCatalogService(fixture.Data, duplicates).ImportDevHubAsync());
        Assert.Equal(prior, File.ReadAllBytes(catalog.CatalogPath));
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("{\"schema\":\"wrong\",\"projects\":[]}")]
    [InlineData("{\"schema\":\"xa-sweep.project-catalog/v1\",\"projects\":null}")]
    [InlineData("{\"schema\":\"xa-sweep.project-catalog/v1\",\"projects\":[null]}")]
    [InlineData("{\"schema\":\"wrong\",\"schema\":\"xa-sweep.project-catalog/v1\",\"projects\":[]}")]
    [InlineData("{\"schema\":\"xa-sweep.project-catalog/v1\",\"projects\":[],\"projects\":[]}")]
    public async Task CorruptCatalogIsNeverSilentlyReplaced(string invalid)
    {
        using var fixture = new CatalogFixture();
        Directory.CreateDirectory(fixture.Data);
        var source = new TestProjectSource([]);
        var catalog = new ProjectCatalogService(fixture.Data, source);
        File.WriteAllText(catalog.CatalogPath, invalid);
        Assert.Throws<InvalidDataException>(() => catalog.Load());
        Assert.Throws<InvalidDataException>(() => catalog.AddManual("New", fixture.Root));
        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.ImportDevHubAsync());
        Assert.Equal(0, source.Reads);
        Assert.Equal(invalid, File.ReadAllText(catalog.CatalogPath));
    }

    [Fact]
    public async Task DuplicateSavedIdsAndForgedSourceIdentityAreRejected()
    {
        using var fixture = new CatalogFixture();
        var catalog = new ProjectCatalogService(fixture.Data, new TestProjectSource([new(1, "One", null, false)]));
        await catalog.ImportDevHubAsync();
        var original = File.ReadAllText(catalog.CatalogPath);
        using var parsed = JsonDocument.Parse(original);
        var entry = parsed.RootElement.GetProperty("projects")[0].GetRawText();
        File.WriteAllText(catalog.CatalogPath, "{\"schema\":\"xa-sweep.project-catalog/v1\",\"projects\":[" + entry + "," + entry + "]}");
        Assert.Throws<InvalidDataException>(() => catalog.Load());
        File.WriteAllText(catalog.CatalogPath, original.Replace("devhub:1", "devhub:2", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => catalog.Load());
    }

    [Fact]
    public async Task ManualEntryAddedDuringImportSurvivesAndCanceledImportDoesNotCommit()
    {
        using var fixture = new CatalogFixture();
        var source = new DelayedProjectSource();
        var catalog = new ProjectCatalogService(fixture.Data, source);
        var pending = catalog.ImportDevHubAsync();
        await source.Started.Task;
        var manual = catalog.AddManual("Added while importing", fixture.Root);
        source.Completion.SetResult([new(42, "DevHub", null, false)]);
        var projects = await pending;
        Assert.Contains(projects, project => project.Id == manual.Id);
        Assert.Contains(projects, project => project.Id == "devhub:42");
        var bytes = File.ReadAllBytes(catalog.CatalogPath);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.ImportDevHubAsync(canceled.Token));
        Assert.Equal(bytes, File.ReadAllBytes(catalog.CatalogPath));
    }

    [Fact]
    public async Task ImportRechecksCatalogAfterNetworkReadsAndPreservesExternalCorruption()
    {
        using var fixture = new CatalogFixture();
        var source = new DelayedProjectSource();
        var catalog = new ProjectCatalogService(fixture.Data, source);
        catalog.AddManual("Initial", fixture.Root);
        var pending = catalog.ImportDevHubAsync();
        await source.Started.Task;
        File.WriteAllText(catalog.CatalogPath, "corrupt during fetch");
        source.Completion.SetResult([new(42, "DevHub", null, false)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => pending);
        Assert.Equal("corrupt during fetch", File.ReadAllText(catalog.CatalogPath));
    }

    [Fact]
    public void LoadDoesNotUseDevHubAndRefreshesAvailabilityWithoutPersisting()
    {
        using var fixture = new CatalogFixture();
        var catalog = new ProjectCatalogService(fixture.Data, new ThrowingProjectSource());
        Assert.Empty(catalog.Load());
        var missing = Path.Combine(fixture.Root, "created-later");
        catalog.AddManual("Future folder", missing);
        var bytes = File.ReadAllBytes(catalog.CatalogPath);
        Directory.CreateDirectory(missing);
        Assert.Equal("Available", Assert.Single(catalog.GetProjects()).Availability);
        Assert.Equal(bytes, File.ReadAllBytes(catalog.CatalogPath));
        Assert.Throws<ArgumentException>(() => catalog.AddManual("Relative", "relative-path"));
    }

    [Fact]
    public async Task HeldTransactionLockRejectsWritersImmediatelyAndPreservesCatalog()
    {
        using var fixture = new CatalogFixture();
        var catalog = new ProjectCatalogService(fixture.Data, new TestProjectSource([new(42, "Imported", null, false)]));
        catalog.AddManual("Keep", fixture.Root);
        var prior = File.ReadAllBytes(catalog.CatalogPath);
        using (var held = new FileStream(catalog.CatalogPath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var manualError = Assert.Throws<IOException>(() => catalog.AddManual("Second", Path.Combine(fixture.Root, "second")));
            Assert.Contains("busy in another XA Sweep window", manualError.Message, StringComparison.Ordinal);
            var importError = await Assert.ThrowsAsync<IOException>(() => catalog.ImportDevHubAsync());
            Assert.Contains("busy in another XA Sweep window", importError.Message, StringComparison.Ordinal);
            Assert.Equal(prior, File.ReadAllBytes(catalog.CatalogPath));
            Assert.Single(catalog.Load());
        }
        await catalog.ImportDevHubAsync();
        Assert.Equal(2, catalog.Load().Count);
        Assert.Empty(Directory.EnumerateFiles(fixture.Data, "*.tmp"));
    }

    [Fact]
    public async Task SeparateCatalogInstancesRereadAndMergeEachCommittedWrite()
    {
        using var fixture = new CatalogFixture();
        var first = new ProjectCatalogService(fixture.Data, new TestProjectSource([new(42, "Imported", null, false)]));
        var second = new ProjectCatalogService(fixture.Data);
        Assert.Empty(first.Load());
        second.AddManual("Other window", fixture.Root);
        await first.ImportDevHubAsync();
        Assert.Equal(2, second.GetProjects().Count);
    }

    [Fact]
    public async Task CatalogWritesRejectJunctionAncestorsWithoutChangingTheirTarget()
    {
        using var fixture = new CatalogFixture();
        var target = Path.Combine(fixture.Root, "target");
        var junction = Path.Combine(fixture.Root, "junction");
        Directory.CreateDirectory(target);
        using var process = new Process { StartInfo = new("powershell") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
        foreach (var argument in new[] { "-NoProfile", "-Command", "$null = New-Item -ItemType Junction -Path '" + junction.Replace("'", "''", StringComparison.Ordinal) + "' -Target '" + target.Replace("'", "''", StringComparison.Ordinal) + "'" }) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        try
        {
            var catalog = new ProjectCatalogService(junction, new TestProjectSource([new(42, "Imported", null, false)]));
            Assert.Throws<IOException>(() => catalog.AddManual("Manual", fixture.Root));
            await Assert.ThrowsAsync<IOException>(() => catalog.ImportDevHubAsync());
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        }
        finally { /* Preserve the generated junction and its target for inspection. */ }
    }

    [Fact]
    public async Task NetworkProjectPathsStayRegisteredWithoutBeingProbedForAvailability()
    {
        using var fixture = new CatalogFixture();
        const string network = @"\\unavailable-xa-sweep-fixture.invalid\share\project";
        var catalog = new ProjectCatalogService(fixture.Data, new TestProjectSource([new(17, "Retained network project", network, false)]));
        var imported = Assert.Single(await catalog.ImportDevHubAsync());
        Assert.Equal(network, imported.RootPath);
        Assert.Equal("UnsupportedPath", imported.Availability);
        Assert.Equal(imported, Assert.Single(catalog.Load()));
    }

    private sealed class TestProjectSource(IReadOnlyList<DevHubProject> projects) : IDevHubProjectSource
    {
        internal IReadOnlyList<DevHubProject> Projects { get; set; } = projects;
        internal int Reads { get; private set; }
        public Task<IReadOnlyList<DevHubProject>> GetProjectsAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult(Projects);
        }
    }

    private sealed class ThrowingProjectSource : IDevHubProjectSource
    {
        public Task<IReadOnlyList<DevHubProject>> GetProjectsAsync(CancellationToken cancellationToken = default) => throw new IOException("Fixture import failure after partial fetch.");
    }

    private sealed class DelayedProjectSource : IDevHubProjectSource
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<IReadOnlyList<DevHubProject>> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<DevHubProject>> GetProjectsAsync(CancellationToken cancellationToken = default)
        {
            Started.SetResult();
            return Completion.Task;
        }
    }
}

internal sealed class CatalogFixture : IDisposable
{
    internal string Root { get; } = Path.Combine(Path.GetTempPath(), "XASweep-catalog-test-" + Guid.NewGuid().ToString("N"));
    internal string Data => Path.Combine(Root, "catalog");
    internal CatalogFixture() => Directory.CreateDirectory(Root);
    public void Dispose()
    {
        var resolved = Path.GetFullPath(Root);
        if (Path.GetDirectoryName(resolved) != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) || !Path.GetFileName(resolved).StartsWith("XASweep-catalog-test-", StringComparison.Ordinal))
            throw new IOException("Unexpected catalog fixture location.");
        // Retained non-destructive fixture: never remove generated files or links.
    }
}
