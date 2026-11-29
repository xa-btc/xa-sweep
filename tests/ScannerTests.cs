using System.IO;
using XASweep.Core;
using Xunit;

namespace XASweep.Tests;

public sealed class Fixture : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "XASweep-fixture-" + Guid.NewGuid().ToString("N"));
    public Fixture() { Directory.CreateDirectory(Root); Git("init", "--quiet"); }
    public (int Code, string Output) Git(params string[] arguments)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(Root)) != Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar) || !Path.GetFileName(Root).StartsWith("XASweep-fixture-", StringComparison.Ordinal)) throw new IOException("Unexpected fixture path.");
        PathSafety.NoLinks(Root);
        if (arguments.Length == 0 || arguments[0] is not ("init" or "add") || arguments.Contains("-C")) throw new IOException("Only fixture-local Git initialization/index setup is allowed.");
        var executable = new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "cmd", "git.exe") }.FirstOrDefault(File.Exists) ?? throw new IOException("Installed Git executable is unavailable.");
        using var process = new System.Diagnostics.Process();
        process.StartInfo = new System.Diagnostics.ProcessStartInfo(executable) { WorkingDirectory = Root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var key in process.StartInfo.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray()) process.StartInfo.Environment.Remove(key);
        process.StartInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        process.StartInfo.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000)) throw new IOException($"Fixture Git setup timed out; PID {process.Id} was left running. Fixture preserved at {Root}");
        Task.WaitAll(output, error);
        if (process.ExitCode != 0) throw new IOException("Fixture Git setup failed: " + error.Result);
        return (process.ExitCode, output.Result);
    }
    public string Add(string relative, string content, int age = 20)
    {
        var file = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-age));
        return file;
    }
    public ScanReport Scan(ScanOptions? options = null) => new ProjectScanner().Scan(Root, options);
    public void Dispose()
    {
        // Preserve fixture bytes, attributes and links for inspection. No teardown deletion.
    }
}

public sealed class ScannerTests
{
    [Fact]
    public void DuplicateBackupRetainsSourceAndPreservesDocs()
    {
        using var f = new Fixture();
        var source = f.Add("src/main.cs", "unique source content 917");
        var duplicate = f.Add("backups/2026-08/main.cs", "unique source content 917");
        var doc = f.Add("backups/2026-08/history.md", "only document copy");
        f.Add("docs/history.md", "only document copy");
        var report = f.Scan();
        var finding = Assert.Single(report.Findings, x => x.Path == duplicate);
        Assert.False(finding.CanRecycle);
        Assert.Equal("Exact duplicate", finding.Kind);
        Assert.Equal(ProjectScanner.Hash(source), finding.Hash);
        Assert.Equal(source, finding.Survivor);
        Assert.False(Assert.Single(report.Findings, x => x.Path == doc).CanRecycle);
        Assert.True(report.Complete);
        Assert.Equal(4, report.FileCount);
    }

    [Fact]
    public void SameNameAndSizeDoNotProveDuplicate()
    {
        using var f = new Fixture();
        f.Add("src/main.cs", "ABC");
        var file = f.Add("backups/main.cs", "XYZ");
        Assert.False(Assert.Single(f.Scan().Findings, x => x.Path == file).CanRecycle);
    }

    [Fact]
    public void TrackedDuplicateCannotBeRecycled()
    {
        using var f = new Fixture();
        f.Add("source.cs", "same tracked contents");
        var file = f.Add("backups/copy.cs", "same tracked contents");
        Assert.Equal(0, f.Git("add", "--", ".").Code);
        Assert.StartsWith("Tracked", GitGuard.State(file));
        Assert.False(Assert.Single(f.Scan().Findings, x => x.Path == file).CanRecycle);
    }

    [Fact]
    public void RecentDuplicateIsProtected()
    {
        using var f = new Fixture();
        f.Add("a.cs", "new snapshot");
        var file = f.Add("backups/b.cs", "new snapshot", 0);
        Assert.False(Assert.Single(f.Scan().Findings, x => x.Path == file).CanRecycle);
    }

    [Fact]
    public void DuplicateOnlyGroupKeepsOneAndUniqueHistoryStays()
    {
        using var f = new Fixture();
        f.Add("backups/a.cs", "duplicate group");
        f.Add("backups/b.cs", "duplicate group");
        f.Add("backups/c.cs", "unique history original");
        var report = f.Scan();
        Assert.Single(report.Findings, x => x.Kind == "Exact duplicate");
        Assert.All(report.Findings, x => Assert.False(x.CanRecycle));
        Assert.Equal(0, report.EligibleBytes);
        Assert.Equal(3, report.FileCount);
    }

    [Fact]
    public void CacheAndRecoveryRulesAreNarrow()
    {
        using var f = new Fixture();
        var pyc = f.Add("__pycache__/module.pyc", "rebuildable bytecode");
        f.Add("xapr/__pycache__/protected.pyc", "retained recovery");
        f.Add("obj/readme.md", "keep docs in outputs");
        f.Add("obj/unique.dll", "unique binary");
        f.Add("notes/__pycache__/note.pyc", "preserve note directories");
        var report = f.Scan();
        Assert.Equal(pyc, Assert.Single(report.Findings, x => x.Kind == "Python bytecode cache").Path);
        Assert.All(report.Findings, x => Assert.False(x.CanRecycle));
    }

    [Fact]
    public void MissingGitBlocksCleanup()
    {
        using var f = new Fixture();
        var sub = Path.Combine(f.Root, "child");
        f.Add("child/__pycache__/code.pyc", "cached bytes");
        // An invalid nested repository must not inherit the parent repository's state.
        File.WriteAllText(Path.Combine(sub, ".git"), "gitdir: missing-repository");
        Assert.All(new ProjectScanner().Scan(sub).Findings, x => Assert.False(x.CanRecycle));
    }

    [Fact]
    public void IncompleteAndCancelledScansCannotAuthorizeCleanup()
    {
        using var f = new Fixture();
        f.Add("__pycache__/one.pyc", "1"); f.Add("__pycache__/two.pyc", "2");
        var report = f.Scan(new(MaxFiles: 1));
        Assert.False(report.Complete); Assert.All(report.Findings, x => Assert.False(x.CanRecycle));
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => new ProjectScanner().Scan(f.Root, cancellation: cancel.Token));
    }

    [Fact]
    public void HashBudgetDoesNotClaimUnverifiedDuplicates()
    {
        using var f = new Fixture();
        f.Add("main.cs", "1234567890"); f.Add("backups/main.cs", "1234567890");
        var report = f.Scan(new(MaxHashBytes: 1));
        Assert.All(report.Findings, x => Assert.False(x.CanRecycle));
        Assert.Contains(report.Warnings, x => x.Contains("budget"));
    }

    [Fact]
    public void PathsReportsAndDiscoveryStayContained()
    {
        using var f = new Fixture();
        f.Add("project/1. build.py", "print('build')");
        f.Add("backups/old/1. build.py", "print('old')");
        var found = ProjectDiscovery.Discover(f.Root);
        Assert.Single(found); Assert.EndsWith("project", found[0].Path);
        Assert.Throws<IOException>(() => PathSafety.Inside(f.Root, f.Root + "-outside/file.cs"));
        var report = f.Scan(); var destination = Path.Combine(f.Root, "report.json");
        ProjectScanner.SaveReport(report, destination);
        Assert.Throws<IOException>(() => ProjectScanner.SaveReport(report, destination));
    }

    [Fact]
    public void StaticAuditIdentifiesBothBuildAndPrepareSignals()
    {
        var build = ScriptAudit.Analyze("1. build.py", "backup = root / f'backup-{datetime.now()}'\nshutil.copytree(root, backup)\nupdate_docs_backup(root)\n");
        Assert.Contains(build, x => x.Kind == "Timestamped backup");
        Assert.Contains(build, x => x.Kind == "Recursive copy or archive");
        Assert.Contains(build, x => x.Kind == "Incremental/hash signal");
        var prep = ScriptAudit.Analyze("2. Prepare_release.py", "shutil.copytree(source, backup)\nprevious = target + '.previous-'\n");
        Assert.Equal("Prepare/release copy or archive", prep[0].Kind);
        Assert.Equal("Release retention", prep[1].Kind);
    }

    [Fact]
    public void LinksAndHardLinksAreRejected()
    {
        using var f = new Fixture();
        var target = f.Add("original.cs", "hard link data");
        var link = Path.Combine(f.Root, "hard.cs");
        Assert.True(CreateHardLink(link, target, IntPtr.Zero));
        Assert.Throws<IOException>(() => ProjectScanner.Hash(target));
        var junction = Path.Combine(f.Root, "junction");
        using var process = new System.Diagnostics.Process { StartInfo = new("powershell") { CreateNoWindow = true } };
        foreach (var argument in new[] { "-NoProfile", "-Command", "$null = New-Item -ItemType Junction -Path '" + junction.Replace("'", "''") + "' -Target '" + f.Root.Replace("'", "''") + "'" }) process.StartInfo.ArgumentList.Add(argument);
        process.Start(); Assert.True(process.WaitForExit(10000)); Assert.Equal(0, process.ExitCode);
        Assert.ThrowsAny<IOException>(() => PathSafety.NoLinks(junction));
        // Retain the junction and all fixture bytes; no cleanup is performed.
    }

    [Fact]
    public void ManagedBackupsRemainWholeEvenWhenBytesMatch()
    {
        using var f = new Fixture();
        f.Add("source.cs", "recovery snapshot source");
        var copy = f.Add("backups/snapshot/source.cs", "recovery snapshot source");
        f.Add("backups/snapshot/backup-manifest.json", "{}");
        f.Add("backups/objects/hash-blob", "recovery snapshot source");
        var report = f.Scan();
        Assert.All(report.Findings, x => Assert.False(x.CanRecycle));
        Assert.Contains("restore contract", Assert.Single(report.Findings, x => x.Path == copy).Reason);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string file, string existing, IntPtr security);
}

