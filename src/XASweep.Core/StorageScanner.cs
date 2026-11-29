using System.Diagnostics;
using System.IO.Enumeration;

namespace XASweep.Core;

/// <summary>Metadata-only storage inventory. Never opens file content, invokes Git/builds, or changes scanned paths.</summary>
public sealed class StorageScanner
{
    private const FileAttributes ExcludedAttributes = PathSafety.ExcludedAttributes;
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    public static IReadOnlyList<StorageDrive> GetDrives()
    {
        var result = new List<StorageDrive>();
        foreach (var drive in DriveInfo.GetDrives()) result.Add(ReadDrive(drive));
        return result.OrderBy(drive => drive.RootPath, PathComparer).ToArray();
    }

    public StorageScanReport Scan(string root, StorageScanOptions? options = null, IProgress<StorageScanProgress>? progress = null, CancellationToken cancellation = default)
    {
        options ??= new();
        ValidateOptions(options);
        var validated = ValidateRoot(root);
        var inventory = new Inventory(validated, options, DateTime.UtcNow);
        var drive = ReadDrive(new DriveInfo(Path.GetPathRoot(validated)!));
        var pending = new Stack<Node>();
        pending.Push(inventory.Nodes[0]);
        var stopwatch = Stopwatch.StartNew();
        long examinedFiles = 0;
        var examinedDirectories = 1;
        var stopping = false;
        progress?.Report(new(0, 1, 0, validated));
        while (pending.Count > 0 && !stopping)
        {
            if (cancellation.IsCancellationRequested) { inventory.Cancelled = true; break; }
            var current = pending.Pop();
            if (stopwatch.ElapsedMilliseconds >= 100)
            {
                progress?.Report(new(inventory.FileCount, inventory.Nodes.Count, inventory.LogicalBytes, current.Path));
                stopwatch.Restart();
            }
            try
            {
                // Recheck every queued directory and its ancestors before enumeration.
                // FileSystemEnumerable does not recurse; links are never queued.
                RejectExcludedAncestors(current.Path);
                var entries = new FileSystemEnumerable<Entry>(current.Path, Transform, new EnumerationOptions
                {
                    RecurseSubdirectories = false,
                    ReturnSpecialDirectories = false,
                    IgnoreInaccessible = false,
                    AttributesToSkip = 0,
                    BufferSize = 64 * 1024
                });
                foreach (var entry in entries)
                {
                    if (cancellation.IsCancellationRequested) { inventory.Cancelled = true; stopping = true; break; }
                    if (entry.IsDirectory)
                    {
                        if (examinedDirectories >= options.MaxDirectories) { inventory.ReachLimit("Directory inventory limit reached."); stopping = true; break; }
                        examinedDirectories++;
                    }
                    else
                    {
                        if (examinedFiles >= options.MaxFiles) { inventory.ReachLimit("File inventory limit reached."); stopping = true; break; }
                        examinedFiles++;
                    }
                    if ((entry.Attributes & ExcludedAttributes) != 0)
                    {
                        current.Incomplete = true;
                        if (entry.IsDirectory) inventory.SkippedDirectories++; else inventory.SkippedFiles++;
                        inventory.Warn("Skipped link, device, offline, or cloud placeholder: " + entry.Path);
                        continue;
                    }
                    if (entry.IsDirectory)
                    {
                        var child = inventory.AddDirectory(entry.Path, current);
                        pending.Push(child);
                    }
                    else inventory.AddFile(current, entry.Path, entry.Bytes, entry.LastWriteUtc);
                    if (stopwatch.ElapsedMilliseconds >= 100)
                    {
                        progress?.Report(new(inventory.FileCount, inventory.Nodes.Count, inventory.LogicalBytes, current.Path));
                        stopwatch.Restart();
                    }
                }
                if (!stopping) current.Enumerated = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                current.Incomplete = true;
                inventory.SkippedDirectories++;
                inventory.Warn("Could not finish folder " + current.Path + ": " + ex.Message);
            }
        }
        if (inventory.Cancelled) inventory.Warn("Scan cancelled; totals include only inventoried entries.");
        progress?.Report(new(inventory.FileCount, inventory.Nodes.Count, inventory.LogicalBytes, validated));
        return inventory.Finish(drive);
    }

    /// <summary>Builds the same hierarchy from an existing project report without accessing the filesystem.</summary>
    public static StorageScanReport FromProjectReport(ScanReport report, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        cancellation.ThrowIfCancellationRequested();
        var root = NormalizePath(report.Root);
        var inventory = new Inventory(root, new StorageScanOptions(), report.StartedUtc);
        var byPath = new Dictionary<string, Node>(PathComparer) { [root] = inventory.Nodes[0] };
        var seenFiles = new HashSet<string>(PathComparer);
        foreach (var file in report.Files)
        {
            cancellation.ThrowIfCancellationRequested();
            var path = NormalizePath(file.Path);
            if (!seenFiles.Add(path))
            {
                inventory.Nodes[0].Incomplete = true;
                inventory.Warn("Duplicate project inventory entry was counted once: " + path);
                continue;
            }
            if (!IsChild(root, path))
            {
                inventory.Nodes[0].Incomplete = true;
                inventory.SkippedFiles++;
                inventory.Warn("Project report entry lies outside its root: " + path);
                continue;
            }
            var parentPath = Path.GetDirectoryName(path)!;
            var missing = new Stack<string>();
            for (var current = parentPath; !byPath.ContainsKey(current); current = Path.GetDirectoryName(current)!) missing.Push(current);
            while (missing.TryPop(out var directory))
            {
                cancellation.ThrowIfCancellationRequested();
                if (inventory.Nodes.Count >= inventory.Options.MaxDirectories) { inventory.ReachLimit("Directory inventory limit reached while adapting the project report."); break; }
                byPath[directory] = inventory.AddDirectory(directory, byPath[Path.GetDirectoryName(directory)!]);
            }
            if (inventory.LimitReached) break;
            if (inventory.FileCount >= inventory.Options.MaxFiles) { inventory.ReachLimit("File inventory limit reached while adapting the project report."); break; }
            inventory.AddFile(byPath[parentPath], path, file.Bytes, file.LastWriteUtc);
        }
        // Project reports list files rather than empty directories, so the hierarchy
        // includes only folders represented by those entries.
        foreach (var node in inventory.Nodes) { cancellation.ThrowIfCancellationRequested(); node.Enumerated = report.Complete; }
        if (!report.Complete) inventory.Nodes[0].Incomplete = true;
        foreach (var warning in report.Warnings) inventory.Warn(warning);
        return inventory.Finish(null, report.FinishedUtc, cancellation);
    }

    private static Entry Transform(ref FileSystemEntry entry) => new(entry.ToFullPath(), entry.IsDirectory, entry.Attributes, entry.IsDirectory ? 0 : entry.Length, entry.LastWriteTimeUtc.UtcDateTime);

    private static string ValidateRoot(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path)) throw new IOException("Choose an absolute local folder or a fixed drive root.");
        var full = NormalizePath(path);
        if (full.StartsWith("\\\\", StringComparison.Ordinal)) throw new IOException("Network shares and device paths are excluded from storage scans.");
        var driveRoot = Path.GetPathRoot(full)!;
        var drive = new DriveInfo(driveRoot);
        if (drive.DriveType is DriveType.Network or DriveType.NoRootDirectory or DriveType.Unknown) throw new IOException("Choose a local storage folder; network and unavailable drives are excluded.");
        if (!Directory.Exists(full)) throw new IOException("The storage folder does not exist or cannot be accessed.");
        if (PathComparer.Equals(Path.TrimEndingDirectorySeparator(full), Path.TrimEndingDirectorySeparator(driveRoot)) && drive.DriveType != DriveType.Fixed)
            throw new IOException("Whole-drive scans require a fixed local drive. Choose a subfolder on other local storage.");
        RejectExcludedAncestors(full);
        return full;
    }

    private static string NormalizePath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static bool IsChild(string root, string path) => path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static void RejectExcludedAncestors(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & ExcludedAttributes) != 0) throw new IOException("Links, devices, offline files, and cloud placeholders are excluded: " + current);
    }

    private static StorageDrive ReadDrive(DriveInfo drive)
    {
        string root = drive.Name;
        string type = "Unknown";
        try
        {
            type = drive.DriveType.ToString();
            if (drive.DriveType == DriveType.Network) return new(root, root, type, null, null, null, null, false, "Network drives are excluded.");
            if (!drive.IsReady) return new(root, root, type, null, null, null, null, false, "Drive is not ready.");
            var total = drive.TotalSize;
            var free = drive.TotalFreeSpace;
            var available = drive.AvailableFreeSpace;
            var label = drive.VolumeLabel;
            return new(root, string.IsNullOrWhiteSpace(label) ? root : label + " (" + root + ")", type, total, free, available, Math.Max(0, total - free), true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(root, root, type, null, null, null, null, false, ex.Message);
        }
    }

    private static void ValidateOptions(StorageScanOptions options)
    {
        if (options.MaxFiles is < 1 or > 10_000_000 || options.MaxDirectories is < 1 or > 500_000 || options.MaxWarnings is < 0 or > 1000 || options.MaxFilesPerDirectory is < 0 or > 1000 || options.MaxLargestFiles is < 0 or > 1000 || options.MaxRetainedFileDetails is < 0 or > 200_000)
            throw new ArgumentOutOfRangeException(nameof(options), "Storage scan limits are outside the supported bounded ranges.");
    }

    private readonly record struct Entry(string Path, bool IsDirectory, FileAttributes Attributes, long Bytes, DateTime LastWriteUtc);

    private sealed class Node(string path, Node? parent)
    {
        internal string Path { get; } = path;
        internal Node? Parent { get; } = parent;
        internal long Bytes;
        internal long Files;
        internal int Directories;
        internal long DirectBytes;
        internal long DirectFiles;
        internal bool Enumerated;
        internal bool Incomplete;
        internal PriorityQueue<StorageFile, long> LargestFiles { get; } = new();
    }

    private sealed class Inventory
    {
        internal StorageScanOptions Options { get; }
        internal List<Node> Nodes { get; } = [];
        internal long FileCount;
        internal long LogicalBytes;
        internal bool Cancelled;
        internal bool LimitReached;
        internal long SkippedFiles;
        internal long SkippedDirectories;
        private readonly DateTime started;
        private readonly List<string> warnings = [];
        private readonly PriorityQueue<StorageFile, long> largest = new();
        private long suppressedWarnings;
        private int retainedLocalFiles;
        private bool detailsTruncated;

        internal Inventory(string root, StorageScanOptions options, DateTime started)
        {
            Options = options;
            this.started = started;
            Nodes.Add(new(root, null));
        }

        internal Node AddDirectory(string path, Node parent)
        {
            var node = new Node(path, parent);
            Nodes.Add(node);
            return node;
        }

        internal void AddFile(Node parent, string path, long bytes, DateTime lastWriteUtc)
        {
            if (bytes < 0 || bytes > long.MaxValue - LogicalBytes)
            {
                parent.Incomplete = true;
                SkippedFiles++;
                Warn("File size is unavailable or exceeds supported aggregate size: " + path);
                return;
            }
            parent.DirectBytes += bytes;
            parent.DirectFiles++;
            LogicalBytes += bytes;
            FileCount++;
            var canGrowLocal = retainedLocalFiles < Options.MaxRetainedFileDetails;
            var keepLocal = ShouldKeep(parent.LargestFiles, bytes, canGrowLocal ? Options.MaxFilesPerDirectory : parent.LargestFiles.Count);
            var keepGlobal = ShouldKeep(largest, bytes, Options.MaxLargestFiles);
            if (!keepLocal) detailsTruncated = true;
            if (!keepLocal && !keepGlobal) return;
            var file = new StorageFile(path, Path.GetFileName(path), bytes, lastWriteUtc);
            if (keepLocal)
            {
                if (parent.LargestFiles.Count >= Options.MaxFilesPerDirectory || !canGrowLocal)
                {
                    parent.LargestFiles.Dequeue();
                    detailsTruncated = true;
                }
                else retainedLocalFiles++;
                parent.LargestFiles.Enqueue(file, bytes);
            }
            if (keepGlobal)
            {
                if (largest.Count >= Options.MaxLargestFiles) largest.Dequeue();
                largest.Enqueue(file, bytes);
            }
        }

        private static bool ShouldKeep(PriorityQueue<StorageFile, long> queue, long bytes, int maximum) => maximum > 0 && (queue.Count < maximum || queue.TryPeek(out _, out var minimum) && bytes > minimum);

        internal void Warn(string warning)
        {
            if (warnings.Count < Options.MaxWarnings) warnings.Add(warning.Length <= 1000 ? warning : warning[..1000]);
            else suppressedWarnings++;
        }

        internal void ReachLimit(string message)
        {
            LimitReached = true;
            Warn(message + " Totals are partial.");
        }

        internal StorageScanReport Finish(StorageDrive? drive, DateTime? finished = null, CancellationToken cancellation = default)
        {
            for (var index = Nodes.Count - 1; index >= 0; index--)
            {
                cancellation.ThrowIfCancellationRequested();
                var node = Nodes[index];
                node.Bytes += node.DirectBytes;
                node.Files += node.DirectFiles;
                node.Incomplete |= !node.Enumerated;
                if (node.Parent is not { } parent) continue;
                parent.Bytes += node.Bytes;
                parent.Files += node.Files;
                parent.Directories += node.Directories + 1;
                parent.Incomplete |= node.Incomplete;
            }
            if (Cancelled || LimitReached) Nodes[0].Incomplete = true;
            var directories = Nodes.Select(node =>
            {
                cancellation.ThrowIfCancellationRequested();
                var files = SortedFiles(node.LargestFiles);
                return new StorageDirectory(node.Path, node.Parent?.Path, Path.GetFileName(node.Path) is { Length: > 0 } name ? name : node.Path, node.Bytes, node.Files, node.Directories, node.DirectBytes, node.DirectFiles, files, node.DirectBytes - files.Sum(file => file.Bytes), node.DirectFiles - files.Length, !node.Incomplete);
            }).OrderByDescending(directory => directory.Bytes).ThenBy(directory => directory.Path, PathComparer).ToArray();
            return new(Nodes[0].Path, started, finished ?? DateTime.UtcNow, LogicalBytes, FileCount, Nodes.Count, !Nodes[0].Incomplete, Cancelled, LimitReached, SkippedFiles, SkippedDirectories, warnings.ToArray(), suppressedWarnings, directories, SortedFiles(largest), drive, detailsTruncated);
        }

        private static StorageFile[] SortedFiles(PriorityQueue<StorageFile, long> queue) => queue.UnorderedItems.Select(item => item.Element).OrderByDescending(file => file.Bytes).ThenBy(file => file.Path, PathComparer).ToArray();
    }
}
