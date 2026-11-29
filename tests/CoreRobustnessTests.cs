using System.IO;
using System.IO.Compression;
using System.Text;
using XASweep.Core;
using Xunit;

namespace XASweep.Tests;

public sealed class CoreRobustnessTests
{
    [Fact]
    public void ExcludedOfflineEntriesMakeTheAnalysisPartialAndWarningsStayBounded()
    {
        using var fixture = new Fixture();
        for (var index = 0; index < 5; index++)
        {
            var path = fixture.Add($"offline-{index}.bin", "retain placeholder fixture");
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Offline);
        }
        fixture.Add("readable.cs", "one readable file");
        var report = fixture.Scan(new(MaxWarnings: 2));
        Assert.False(report.Complete);
        Assert.Equal(1, report.FileCount);
        Assert.Equal(2, report.Warnings.Count);
        Assert.Contains(report.Warnings, warning => warning.Contains("suppressed", StringComparison.Ordinal));
    }

    [Fact]
    public void EmptyDirectoryInventoryIsBoundedEvenWithoutAnyFiles()
    {
        using var fixture = new Fixture();
        for (var index = 0; index < 5; index++) Directory.CreateDirectory(Path.Combine(fixture.Root, "empty-" + index));
        var report = fixture.Scan(new(MaxDirectories: 2));
        Assert.False(report.Complete);
        Assert.Empty(report.Files);
        Assert.Contains(report.Warnings, warning => warning.Contains("Directory inventory limit", StringComparison.Ordinal));
    }

    [Fact]
    public void UniqueBytecodeDoesNotOpenContentOrBypassTheHashBudget()
    {
        using var fixture = new Fixture();
        var cache = fixture.Add("__pycache__/unique.pyc", new string('x', 100));
        using var held = new FileStream(cache, FileMode.Open, FileAccess.Read, FileShare.None);
        var report = fixture.Scan(new(MaxHashBytes: 1));
        Assert.True(report.Complete);
        var finding = Assert.Single(report.Findings);
        Assert.Equal("Python bytecode cache", finding.Kind);
        Assert.Null(finding.Hash);
        Assert.False(finding.CanRecycle);
    }

    [Fact]
    public void ChangedFileCannotBecomeDuplicateEvidenceFromStaleInventory()
    {
        using var fixture = new Fixture();
        var source = fixture.Add("source.cs", "same source data");
        fixture.Add("backups/copy.cs", "same source data");
        var changed = false;
        var report = new ProjectScanner().Scan(fixture.Root, progress: new CallbackProgress(progress =>
        {
            if (changed || progress.Stage != "Hashing" || progress.Path != "source.cs") return;
            File.AppendAllText(source, " fixture revision");
            changed = true;
        }));
        Assert.True(changed);
        Assert.False(report.Complete);
        Assert.DoesNotContain(report.Findings, finding => finding.Kind == "Exact duplicate");
        Assert.Contains(report.Warnings, warning => warning.Contains("changed since inventory", StringComparison.Ordinal));
        Assert.EndsWith(" fixture revision", File.ReadAllText(source));
    }

    [Fact]
    public void ScriptBudgetsReportOmittedEvidenceAndCapSignals()
    {
        using var fixture = new Fixture();
        fixture.Add("1. build.py", "shutil.copytree(root, backup)\nshutil.copytree(root, other)\n");
        foreach (var options in new[] { new ScanOptions(MaxScriptFiles: 0), new ScanOptions(MaxScriptBytes: 1), new ScanOptions(MaxScriptFindings: 0) })
        {
            var report = fixture.Scan(options);
            Assert.False(report.Complete);
            Assert.Empty(report.ScriptFindings);
            Assert.Contains(report.Warnings, warning => warning.Contains("Script inspection budget", StringComparison.Ordinal));
        }
        var limited = fixture.Scan(new(MaxScriptFindings: 1));
        Assert.False(limited.Complete);
        Assert.Single(limited.ScriptFindings);
        Assert.Contains(limited.Warnings, warning => warning.Contains("Script finding limit", StringComparison.Ordinal));
    }

    [Fact]
    public void ArchiveBudgetAndMalformedMetadataAreExplicitlyPartial()
    {
        using var fixture = new Fixture();
        var archive = Path.Combine(fixture.Root, "release.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("module.dll").Open())) writer.Write("fixture payload");
        var report = fixture.Scan(new(MaxArchives: 0));
        Assert.False(report.Complete);
        Assert.Contains(report.Warnings, warning => warning.Contains("ZIP inspection budget", StringComparison.Ordinal));
        Assert.All(report.Findings, finding => Assert.False(finding.CanRecycle));
    }

    [Fact]
    public void ScriptExamplesCommentsAndDocstringsCannotPretendToBeExecutedCalls()
    {
        var text = "# shutil.copytree(root, backup)\nhelp = 'ZipFile(example)'\n\"\"\"\nmake_archive(root)\nupdate_docs_backup(root)\n\"\"\"\nbackup = root # datetime.now()\nprevious = root # '.previous-'\n";
        Assert.Empty(ScriptAudit.Analyze("1. build.py", text));
        var real = ScriptAudit.Analyze("2. Prepare_release.py", text + "shutil.copytree(root, backup) # real call\n");
        Assert.Equal("Prepare/release copy or archive", Assert.Single(real).Kind);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => ScriptAudit.Analyze("script.py", text, cancellation: cancellation.Token));
    }

    [Fact]
    public void GitQueriesRejectMutationAndDisableAmbientHelpers()
    {
        Assert.Throws<NotSupportedException>(() => GitGuard.Run(Path.GetTempPath(), "add", "."));
        var start = GitGuard.CreateStartInfo(Path.GetTempPath(), ["ls-files", "--cached", "-z"]);
        Assert.True(Path.IsPathFullyQualified(start.FileName));
        Assert.False(start.UseShellExecute);
        Assert.True(start.CreateNoWindow);
        Assert.Contains("--no-optional-locks", start.ArgumentList);
        Assert.Contains("core.fsmonitor=false", start.ArgumentList);
        Assert.Contains("core.untrackedCache=false", start.ArgumentList);
        Assert.Contains("core.hooksPath=NUL", start.ArgumentList);
        Assert.Equal("0", start.Environment["GIT_OPTIONAL_LOCKS"]);
        Assert.Equal("0", start.Environment["GIT_TERMINAL_PROMPT"]);
        Assert.Equal("1", start.Environment["GIT_CONFIG_NOSYSTEM"]);
        Assert.Equal("NUL", start.Environment["GIT_CONFIG_GLOBAL"]);
        Assert.DoesNotContain("GIT_DIR", start.Environment.Keys);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => GitGuard.Run(Path.GetTempPath(), cancellation.Token, "ls-files"));
    }

    [Fact]
    public async Task OversizedGitOutputIsDrainedWithOnlyABoundedPrefixRetained()
    {
        using var reader = new StringReader(new string('x', 100000));
        var result = await GitGuard.DrainBoundedAsync(reader, 512);
        Assert.True(result.Truncated);
        Assert.Equal(new string('x', 512), result.Text);
        Assert.Equal(-1, reader.Peek());
    }

    [Theory]
    [InlineData("backups/auth.p12")]
    [InlineData("backups/account.keystore")]
    [InlineData("backups/account.jks")]
    [InlineData("backups/project.db-wal")]
    [InlineData("backups/project.sqlite-shm")]
    [InlineData("backups/.env.production")]
    [InlineData("notes/output.dll")]
    public void CredentialsDataAndNotesKeepProtectedClassification(string path)
    {
        Assert.True(Rules.IsDocumentation(path));
        Assert.False(Rules.DuplicateAllowed(path));
        Assert.Equal("Documents / data", Rules.Category(path));
    }

    [Fact]
    public void ReviewBytesCountEachInventoriedFileOnlyOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), "XASweep-synthetic-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "backup.bin");
        var now = DateTime.UtcNow;
        var file = new FileEntry(path, "backup.bin", 7, now, "Backups", "Unknown");
        var finding = new Finding(path, 7, "Exact duplicate", "Read-only", false, null, null, now);
        var report = new ScanReport(root, now, now, 7, 1, true, [], [file, file], [finding, finding, finding with { Path = Path.Combine(root, "not-in-inventory") }], [], []);
        Assert.Equal(7, report.ReviewBytes);
        Assert.Equal(0, report.EligibleBytes);
    }

    private sealed class CallbackProgress(Action<ScanProgress> callback) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => callback(value);
    }
}
