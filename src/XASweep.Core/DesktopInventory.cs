using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace XASweep.Core;

/// <summary>Read-only operating-system inventories. No uninstall, process-control, or file mutation operations.</summary>
public sealed class DesktopInventory : IDesktopInventory
{
    private readonly DesktopInventoryLimits limits;
    private static readonly SemaphoreSlim RecycleQueryGate = new(1, 1);
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const FileAttributes ExcludedAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device |
        (FileAttributes)0x00040000 | (FileAttributes)0x00400000;
    public DesktopInventory(DesktopInventoryLimits? limits = null)
    {
        this.limits = limits ?? new();
        if (this.limits.MaximumApplications is < 1 or > 20000 || this.limits.MaximumProcesses is < 1 or > 20000 ||
            this.limits.MaximumFiles is < 1 or > 200000 || this.limits.MaximumDepth is < 1 or > 64 ||
            this.limits.MaximumSeconds is < 1 or > 60 || this.limits.CpuSampleMilliseconds is < 100 or > 2000)
            throw new ArgumentOutOfRangeException(nameof(limits), "Inventory limits are outside the supported bounds.");
    }

    public Task<DesktopSnapshot<InstalledApplication>> ReadApplicationsAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => OperatingSystem.IsWindows() ? ReadWindowsApplications(cancellationToken) :
            new DesktopSnapshot<InstalledApplication>(DateTime.UtcNow, [], ["Windows registry application inventory is unavailable on this platform."], false), cancellationToken);

    [SupportedOSPlatform("windows")]
    private DesktopSnapshot<InstalledApplication> ReadWindowsApplications(CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var applications = new List<InstalledApplication>();
        var warnings = new List<string>
        {
            "Coverage: machine and current-user uninstall registrations in 32-bit and 64-bit registry views. Microsoft Store/MSIX packages, other users, and portable apps are not comprehensively enumerated.",
            "Estimated sizes are publisher-supplied registry metadata, not measured disk usage. Uninstall availability is informational; no uninstall command is exposed or run."
        };
        var complete = true;
        var examined = 0;
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = $"{(hive == RegistryHive.LocalMachine ? "Machine" : "Current user")} · {(view == RegistryView.Registry64 ? "64-bit" : "32-bit")} registry";
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = baseKey.OpenSubKey(UninstallKey, writable: false);
                if (uninstall is null) continue;
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (++examined > limits.MaximumApplications || clock.Elapsed.TotalSeconds >= limits.MaximumSeconds)
                    {
                        Warn(warnings, "Application enumeration reached its entry or time limit; results are partial.");
                        return new(DateTime.UtcNow, SortApplications(applications), warnings, false);
                    }
                    try
                    {
                        using var key = uninstall.OpenSubKey(name, writable: false);
                        if (key is null) continue;
                        string? Text(string field) => key.GetValue(field, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                        var registration = new ApplicationRegistration($"{hive}/{view}/{name}", Text("DisplayName"), Text("Publisher"), Text("DisplayVersion"),
                            Text("InstallLocation"), key.GetValue("EstimatedSize"), source,
                            !string.IsNullOrWhiteSpace(Text("UninstallString")) || !string.IsNullOrWhiteSpace(Text("QuietUninstallString")),
                            key.GetValue("SystemComponent") is int component && component == 1);
                        if (FromRegistration(registration) is { } application) applications.Add(application);
                    }
                    catch (Exception error) when (IsAccessFailure(error)) { complete = false; Warn(warnings, $"An application entry in {source} was inaccessible or changed during refresh."); }
                }
            }
            catch (Exception error) when (IsAccessFailure(error)) { complete = false; Warn(warnings, $"Could not read {source}: {error.Message}"); }
        }
        return new(DateTime.UtcNow, SortApplications(applications), warnings, complete);
    }

    private static InstalledApplication[] SortApplications(IEnumerable<InstalledApplication> applications) =>
        applications.OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase).ThenBy(app => app.Source).ThenBy(app => app.Id).ToArray();

    public static InstalledApplication? FromRegistration(ApplicationRegistration registration)
    {
        if (string.IsNullOrWhiteSpace(registration.Name)) return null;
        long? kilobytes = registration.EstimatedKilobytes switch
        {
            int value => unchecked((uint)value), // Registry DWORD values above Int32.MaxValue are unsigned sizes.
            uint value => value,
            long value when value >= 0 => value,
            _ => null
        };
        var bytes = kilobytes is >= 0 and <= long.MaxValue / 1024 ? kilobytes * 1024 : null;
        return new(registration.Id, registration.Name.Trim(), registration.Publisher ?? "Unavailable", registration.Version ?? "Unavailable",
            string.IsNullOrWhiteSpace(registration.InstallLocation) ? null : registration.InstallLocation.Trim().Trim('"'), bytes,
            registration.Source, registration.UninstallAvailable, registration.SystemComponent,
            registration.SystemComponent ? "Publisher marked this registration as a system component. Preserve and review its owning product." : "Registered application; duplicates can represent distinct versions, components, or registry views.");
    }

    public async Task<DesktopSnapshot<RunningProcess>> ReadProcessesAsync(CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        var warnings = new List<string> { "CPU is sampled over a short interval and normalized across logical processors. Memory is current working set, not installed size. Protected or exited processes may have unavailable fields." };
        var complete = true;
        var samples = await Task.Run(() =>
        {
            var result = new List<ProcessSample>();
            var processes = Process.GetProcesses();
            try
            {
                foreach (var process in processes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (result.Count >= limits.MaximumProcesses || clock.Elapsed.TotalSeconds >= limits.MaximumSeconds) { complete = false; break; }
                    var id = process.Id;
                    var name = TryRead(() => process.ProcessName, "Unavailable");
                    var started = TryRead<DateTime?>(() => process.StartTime.ToUniversalTime(), null);
                    var cpu = TryRead<TimeSpan?>(() => process.TotalProcessorTime, null);
                    var path = TryRead(() => process.MainModule?.FileName, null);
                    var memory = TryRead<long?>(() => process.WorkingSet64, null);
                    result.Add(new(id, name, path, memory, started, cpu, Stopwatch.GetTimestamp()));
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
            return result;
        }, cancellationToken);
        await Task.Delay(limits.CpuSampleMilliseconds, cancellationToken);
        var rows = await Task.Run(() =>
        {
            var result = new List<RunningProcess>();
            for (var index = 0; index < samples.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sample = samples[index];
                if (clock.Elapsed.TotalSeconds >= limits.MaximumSeconds)
                {
                    complete = false;
                    // Retain metadata already read rather than presenting an empty process list
                    // merely because the second CPU sample exceeded its budget.
                    result.AddRange(samples.Skip(index).Select(initial => new RunningProcess(initial.Id, initial.Name, initial.Path,
                        initial.Memory, null, initial.StartedUtc, "CPU sample budget exhausted; initial metadata retained")));
                    break;
                }
                try
                {
                    using var process = Process.GetProcessById(sample.Id);
                    var started = TryRead<DateTime?>(() => process.StartTime.ToUniversalTime(), null);
                    if (sample.StartedUtc is not null && started is not null && sample.StartedUtc != started)
                    {
                        result.Add(new(sample.Id, sample.Name, sample.Path, sample.Memory, null, sample.StartedUtc, "Process exited; PID was reused during sampling"));
                        continue;
                    }
                    var cpu = TryRead<TimeSpan?>(() => process.TotalProcessorTime, null);
                    var percent = sample.StartedUtc is not null && started == sample.StartedUtc && sample.Cpu is not null && cpu is not null
                        ? CalculateCpuPercent(sample.Cpu.Value, cpu.Value, Stopwatch.GetElapsedTime(sample.Timestamp), Environment.ProcessorCount) : null;
                    var verifiedIdentity = sample.StartedUtc is not null && started == sample.StartedUtc;
                    result.Add(new(sample.Id, sample.Name, sample.Path, verifiedIdentity ? TryRead<long?>(() => process.WorkingSet64, sample.Memory) : sample.Memory, percent,
                        sample.StartedUtc, percent is null || sample.Path is null ? "Some fields unavailable (access restriction or process exit)" : "Sampled"));
                }
                catch (Exception error) when (IsProcessFailure(error))
                {
                    result.Add(new(sample.Id, sample.Name, sample.Path, sample.Memory, null, sample.StartedUtc, "Exited or inaccessible during sampling"));
                }
            }
            return result.OrderByDescending(process => process.WorkingSetBytes ?? -1).ThenBy(process => process.ProcessId).ToArray();
        }, cancellationToken);
        if (!complete) Warn(warnings, "Process enumeration reached its count or time limit; results are partial.");
        return new(DateTime.UtcNow, rows, warnings, complete);
    }

    public static double? CalculateCpuPercent(TimeSpan before, TimeSpan after, TimeSpan elapsed, int processors)
    {
        if (processors < 1 || elapsed <= TimeSpan.Zero || after < before) return null;
        return Math.Clamp((after - before).TotalMilliseconds / elapsed.TotalMilliseconds / processors * 100, 0, 100);
    }

    public async Task<DesktopSnapshot<DesktopLocationReview>> ReadDesktopAsync(CancellationToken cancellationToken = default)
    {
        var targets = new List<DesktopReviewTarget>
        {
            new("Current-user temporary files", System.IO.Path.GetTempPath(), "Review", "Temporary files may belong to running applications. Review with the owning tools; age alone never establishes that a file is disposable."),
            new("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Preserve", "Personal files, shortcuts, project work, and history are preserved. Organize only after reviewing exact paths and ownership.")
        };
        if (OperatingSystem.IsWindows())
        {
            targets.Add(new("Windows temporary files", System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"), "Review", "System and installer working files may be active. Access restrictions are reported; no elevation or cleanup is attempted."));
            targets.Add(new("Downloads", GetDownloadsPath(), "Preserve", "Downloads can contain unique documents, installers, receipts, and recovery material. No file is classified as safe to delete by age or extension."));
        }
        var snapshot = await ReadLocationsAsync(targets, cancellationToken);
        if (!OperatingSystem.IsWindows()) return snapshot;
        var recycle = await ReadRecycleBinBoundedAsync(cancellationToken);
        return snapshot with { Items = snapshot.Items.Append(recycle).ToArray(), Complete = snapshot.Complete && recycle.Complete };
    }

    public Task<DesktopSnapshot<DesktopLocationReview>> ReadLocationsAsync(IEnumerable<DesktopReviewTarget> targets, CancellationToken cancellationToken = default)
    {
        var roots = targets.Take(17).ToArray();
        if (roots.Length > 16) throw new ArgumentException("Review at most 16 locations in one refresh.", nameof(targets));
        return Task.Run(() => ReadLocations(roots, cancellationToken), cancellationToken);
    }

    private DesktopSnapshot<DesktopLocationReview> ReadLocations(DesktopReviewTarget[] targets, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var warnings = new List<string> { "Read-only metadata review. Logical bytes can overcount hard links or compressed files. Links, cloud placeholders, remote paths, and inaccessible entries are excluded. No reclaimable-space guarantee or deletion action is provided." };
        var result = new List<DesktopLocationReview>();
        var totalEntries = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var targetIndex = 0; targetIndex < targets.Length; targetIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = targets[targetIndex];
            var complete = true;
            var traversed = false;
            var rootEntries = 0;
            long files = 0, bytes = 0, older = 0, protectedFiles = 0;
            try
            {
                if (string.IsNullOrWhiteSpace(target.Path)) throw new IOException("Windows did not provide this folder location.");
                var root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(target.Path));
                if (!seen.Add(root)) continue;
                var remainingRoots = targets.Length - targetIndex;
                var remainingSeconds = limits.MaximumSeconds - clock.Elapsed.TotalSeconds;
                var remainingEntries = limits.MaximumFiles - totalEntries;
                if (remainingSeconds <= 0 || remainingEntries <= 0)
                {
                    result.Add(new(target.Name, root, null, null, null, null, false, target.Classification,
                        "Not visited: the shared review budget was exhausted. " + target.Recommendation));
                    Warn(warnings, $"{target.Name}: not visited because the shared review budget was exhausted; counts are unavailable.");
                    continue;
                }
                // Reserve a fair share for every remaining root. Time or entries not used by
                // a small/inaccessible root become available to the following locations.
                var rootDeadline = clock.Elapsed.TotalSeconds + remainingSeconds / remainingRoots;
                var rootEntryBudget = (remainingEntries + remainingRoots - 1) / remainingRoots;
                bool BudgetReached() => rootEntries >= rootEntryBudget || totalEntries >= limits.MaximumFiles ||
                    clock.Elapsed.TotalSeconds >= rootDeadline || clock.Elapsed.TotalSeconds >= limits.MaximumSeconds;
                EnsureLocalDirectory(root);
                var pending = new Stack<(string Path, int Depth)>();
                pending.Push((root, 0));
                while (pending.Count != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (BudgetReached()) { complete = false; Warn(warnings, $"{target.Name}: its reserved entry or time budget was reached; later locations retain their shares."); break; }
                    var directory = pending.Pop();
                    try
                    {
                        EnsureLocalDirectory(directory.Path);
                        var protectedDirectory = Rules.IsRecovery(directory.Path) || Rules.IsManagedRecovery(System.IO.Path.Combine(directory.Path, "_inventory-entry"));
                        var directoryBudgetReached = false;
                        foreach (var entry in Directory.EnumerateFileSystemEntries(directory.Path))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (BudgetReached()) { complete = false; directoryBudgetReached = true; break; }
                            totalEntries++;
                            rootEntries++;
                            traversed = true;
                            try
                            {
                                var attributes = File.GetAttributes(entry);
                                if ((attributes & ExcludedAttributes) != 0) { complete = false; continue; }
                                if ((attributes & FileAttributes.Directory) != 0)
                                {
                                    if (directory.Depth < limits.MaximumDepth) pending.Push((entry, directory.Depth + 1)); else complete = false;
                                    continue;
                                }
                                var info = new FileInfo(entry);
                                bytes = checked(bytes + info.Length); files++;
                                if (info.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30)) older++;
                                if (protectedDirectory || Rules.IsDocumentation(entry)) protectedFiles++;
                            }
                            catch (Exception error) when (IsAccessFailure(error)) { complete = false; }
                        }
                        // A successfully enumerated empty directory is a real zero. A root
                        // whose enumeration never began must retain unavailable counts.
                        if (!directoryBudgetReached) traversed = true;
                    }
                    catch (Exception error) when (IsAccessFailure(error)) { complete = false; Warn(warnings, $"Some entries in {target.Name} were inaccessible, linked, or changed during refresh."); }
                }
                var knownCounts = traversed && (complete || files > 0);
                result.Add(new(target.Name, root, knownCounts ? files : null, knownCounts ? bytes : null,
                    knownCounts ? older : null, knownCounts ? protectedFiles : null, complete, target.Classification,
                    traversed ? target.Recommendation : "Not visited within the available review budget, or enumeration was inaccessible. " + target.Recommendation));
                if (!complete) Warn(warnings, $"{target.Name}: partial counts; skipped entries or scan limits apply.");
            }
            catch (Exception error) when (IsAccessFailure(error) || error is ArgumentException or NotSupportedException)
            {
                result.Add(new(target.Name, target.Path, null, null, null, null, false, "Preserve", "Unavailable: " + error.Message + " No action was taken."));
                Warn(warnings, $"{target.Name} could not be reviewed completely.");
            }
        }
        return new(DateTime.UtcNow, result, warnings, result.All(location => location.Complete));
    }

    private static void EnsureLocalDirectory(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException("Remote and device paths are excluded from desktop review.");
        if (OperatingSystem.IsWindows() && new DriveInfo(System.IO.Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
            throw new IOException("Only local fixed-drive locations are included in desktop review.");
        for (string? current = path; current is not null; current = System.IO.Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & ExcludedAttributes) != 0)
                throw new IOException("Linked or cloud-placeholder locations are excluded.");
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException("The folder is missing or inaccessible.");
    }

    private static async Task<DesktopLocationReview> ReadRecycleBinBoundedAsync(CancellationToken cancellationToken)
    {
        static DesktopLocationReview Unavailable(string reason) => new("Recycle Bin", "Windows Recycle Bin · current user", null, null, null, null, false, "Preserve", reason + " Nothing was changed.");
        if (!await RecycleQueryGate.WaitAsync(TimeSpan.FromMilliseconds(100), cancellationToken))
            return Unavailable("A previous Windows shell query is still pending.");
        var task = Task.Run(() =>
        {
            try { return OperatingSystem.IsWindows() ? ReadRecycleBin(CancellationToken.None) : Unavailable("Windows shell totals are unavailable."); }
            finally { RecycleQueryGate.Release(); }
        });
        _ = task.ContinueWith(completed => _ = completed.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        try { return await task.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken); }
        catch (TimeoutException) { return Unavailable("Windows shell totals exceeded the three-second response budget."); }
    }

    [SupportedOSPlatform("windows")]
    private static string GetDownloadsPath()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        var result = SHGetKnownFolderPath(ref id, 0x4000, IntPtr.Zero, out var path); // KF_FLAG_DONT_VERIFY: get the configured path without probing a remote redirect.
        try { return result == 0 && path != IntPtr.Zero ? Marshal.PtrToStringUni(path) ?? "" : ""; }
        finally { if (path != IntPtr.Zero) Marshal.FreeCoTaskMem(path); }
    }

    [SupportedOSPlatform("windows")]
    private static DesktopLocationReview ReadRecycleBin(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = new RecycleInformation { Size = (uint)Marshal.SizeOf<RecycleInformation>() };
        var status = SHQueryRecycleBinW(null, ref info);
        cancellationToken.ThrowIfCancellationRequested();
        return new("Recycle Bin", "Windows Recycle Bin · current user", status == 0 ? info.Items : null, status == 0 ? info.Bytes : null,
            null, null, status == 0, "Preserve", status == 0 ? "Windows shell aggregate only; retained files remain recoverable. XA Sweep does not enumerate, restore, or empty the bin." : "The Windows shell could not return Recycle Bin totals. Nothing was changed.");
    }

    private static T TryRead<T>(Func<T> read, T fallback) { try { return read(); } catch (Exception error) when (IsProcessFailure(error)) { return fallback; } }
    private static bool IsAccessFailure(Exception error) => error is IOException or UnauthorizedAccessException or System.Security.SecurityException or OverflowException;
    private static bool IsProcessFailure(Exception error) => error is Win32Exception or InvalidOperationException or NotSupportedException or ArgumentException or UnauthorizedAccessException;
    private static void Warn(List<string> warnings, string message) { if (warnings.Count < 30 && !warnings.Contains(message, StringComparer.Ordinal)) warnings.Add(message); }
    private sealed record ProcessSample(int Id, string Name, string? Path, long? Memory, DateTime? StartedUtc, TimeSpan? Cpu, long Timestamp);
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct RecycleInformation { public uint Size; public long Bytes; public long Items; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? root, ref RecycleInformation information);
    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
}
