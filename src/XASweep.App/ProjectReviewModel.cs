using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using XASweep.Core;

namespace XASweep.App;

public sealed record ReviewFilterOption(string Id, string Label);

public sealed class ReviewFile
{
    public string Path { get; }
    public string RelativePath { get; }
    public string Name => System.IO.Path.GetFileName(RelativePath);
    public long Bytes { get; }
    public string Size => ProjectReviewModel.FormatBytes(Bytes);
    public string Category { get; }
    public bool IsPreservedMaterial { get; }
    public IReadOnlyList<Finding> Findings { get; }
    public string FindingSummary => Findings.Count == 0 ? "No storage finding" : string.Join("; ", Findings.Select(f => ProjectReviewModel.FriendlyKind(f.Kind)).Distinct());
    public string Preservation => IsPreservedMaterial ? "Documents / recovery preserved" : "Read-only review";
    public DateTime LastWriteUtc { get; }
    public string? Hash { get; }
    public string Git { get; }

    internal ReviewFile(FileEntry file, IReadOnlyList<Finding> findings)
    {
        Path = file.Path;
        RelativePath = file.RelativePath.Replace('/', '\\');
        Bytes = file.Bytes;
        Category = ProjectReviewModel.FriendlyCategory(file.Category);
        IsPreservedMaterial = Rules.IsDocumentation(RelativePath) || Rules.IsRecovery(RelativePath) || file.Category is "Documents / data" or "Protected configuration";
        Findings = findings;
        LastWriteUtc = file.LastWriteUtc;
        Hash = file.Hash;
        Git = file.Git;
    }

    public string Details()
    {
        var text = new StringBuilder();
        text.AppendLine(Name).AppendLine().AppendLine("Path: " + Path).AppendLine("Size: " + Size + $" ({Bytes:N0} bytes)").AppendLine("Group: " + Category);
        text.AppendLine("Last changed (UTC): " + LastWriteUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        text.AppendLine("Git: " + Git).AppendLine("Git tracking does not establish publication or safe removal.");
        text.AppendLine().AppendLine(IsPreservedMaterial ? "PRESERVED: Documents, data and recovery inputs stay intact." : "READ-ONLY: This view does not modify or remove files.");
        if (Findings.Count == 0)
            text.AppendLine().AppendLine("No storage finding was raised for this file. It is included as inventory context.").AppendLine("SHA-256: " + (Hash ?? "Not available in this scan"));
        foreach (var finding in Findings)
        {
            text.AppendLine().AppendLine(ProjectReviewModel.FriendlyKind(finding.Kind)).AppendLine("Reason: " + finding.Reason);
            text.AppendLine("Retained / comparison copy: " + (finding.Survivor ?? "No comparison copy identified"));
            text.AppendLine("SHA-256: " + (finding.Hash ?? Hash ?? "Not available in this scan"));
            if (finding.Kind == "Matching ZIP inventory") text.AppendLine("ZIP metadata correspondence is not proof of identical payloads or publication.");
        }
        return text.ToString().TrimEnd();
    }
}

public sealed class ReviewFolder
{
    internal Dictionary<string, ReviewFolder> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal List<ReviewFile> Files { get; } = new();
    public string Name { get; }
    public string RelativePath { get; }
    public long Bytes { get; internal set; }
    public int FileCount { get; internal set; }
    public int FindingCount { get; internal set; }
    public int PreservedFileCount { get; internal set; }
    public long PreservedBytes { get; internal set; }
    public int DirectFolderCount => Folders.Count;
    public int DirectFileCount => Files.Count;
    public int ChildCount => Folders.Count + Files.Count;
    internal ReviewFolder(string name, string relativePath) { Name = name; RelativePath = relativePath; }
    public string Details() => $"{Name}\n\nFolder: {RelativePath}\nMatching size: {ProjectReviewModel.FormatBytes(Bytes)} ({Bytes:N0} bytes)\nMatching files: {FileCount:N0}\nStorage findings: {FindingCount:N0}\nDocuments / recovery preserved: {PreservedFileCount:N0} files ({ProjectReviewModel.FormatBytes(PreservedBytes)})\n\nDirect children: {DirectFolderCount:N0} folders and {DirectFileCount:N0} files.\n\nTotals include every matching descendant, including entries that have not been expanded or paged into view. Each file is counted once even if it has multiple findings. All files remain untouched.";
}

public sealed record ProjectReviewResult(ReviewFolder Root, IReadOnlyList<ReviewFile> Files, int InventoryFileCount, bool Complete);

/// <summary>A read-only presentation index. It never opens, changes, or deletes project files.</summary>
public sealed class ProjectReviewModel
{
    public const string All = "";
    public const string WithoutFindings = "__without_findings";
    private readonly IReadOnlyList<ReviewFile> files;
    public string RootPath { get; }
    public bool Complete { get; }
    public int FileCount => files.Count;
    public long TotalBytes { get; }
    public int PreservedFileCount { get; }
    public long PreservedBytes { get; }
    public IReadOnlyList<ReviewFilterOption> Categories { get; }
    public IReadOnlyList<ReviewFilterOption> Kinds { get; }

    private ProjectReviewModel(ScanReport report, List<ReviewFile> indexed)
    {
        RootPath = report.Root;
        Complete = report.Complete;
        files = indexed.OrderByDescending(file => file.Bytes).ThenBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();
        TotalBytes = files.Sum(file => file.Bytes);
        PreservedFileCount = files.Count(file => file.IsPreservedMaterial);
        PreservedBytes = files.Where(file => file.IsPreservedMaterial).Sum(file => file.Bytes);
        Categories = new[] { new ReviewFilterOption(All, $"All groups ({FileCount:N0} files)") }
            .Concat(files.GroupBy(file => file.Category).OrderByDescending(group => group.Sum(file => file.Bytes)).ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                .Select(group => new ReviewFilterOption(group.Key, $"{group.Key} ({group.Count():N0} files / {FormatBytes(group.Sum(file => file.Bytes))})"))).ToArray();
        Kinds = new[] { new ReviewFilterOption(All, "All finding types"), new ReviewFilterOption(WithoutFindings, "Files without storage findings") }
            .Concat(files.SelectMany(file => file.Findings).Select(finding => finding.Kind).Distinct(StringComparer.Ordinal).OrderBy(kind => FriendlyKind(kind), StringComparer.OrdinalIgnoreCase)
                .Select(kind => new ReviewFilterOption(kind, FriendlyKind(kind)))).ToArray();
    }

    public static ProjectReviewModel Create(ScanReport report, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var findingsByPath = new Dictionary<string, List<Finding>>(StringComparer.OrdinalIgnoreCase);
        foreach (var finding in report.Findings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = NormalizePath(finding.Path);
            if (!findingsByPath.TryGetValue(key, out var values)) findingsByPath[key] = values = new List<Finding>();
            values.Add(finding);
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexed = new List<ReviewFile>(report.Files.Count);
        foreach (var file in report.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = NormalizePath(file.Path);
            if (!seen.Add(key)) continue;
            indexed.Add(new ReviewFile(file, findingsByPath.TryGetValue(key, out var values) ? values.ToArray() : Array.Empty<Finding>()));
        }
        // Keep a finding visible even if a future report supplies a partial file inventory.
        foreach (var pair in findingsByPath)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add(pair.Key)) continue;
            var finding = pair.Value[0];
            var relative = System.IO.Path.GetRelativePath(report.Root, finding.Path);
            if (System.IO.Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal)) relative = "[Outside inventory]\\" + System.IO.Path.GetFileName(finding.Path);
            indexed.Add(new ReviewFile(new FileEntry(finding.Path, relative, finding.Bytes, finding.LastWriteUtc, Rules.Category(relative), "Not checked", finding.Hash), pair.Value.ToArray()));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new ProjectReviewModel(report, indexed);
    }

    public ProjectReviewResult Filter(string? search = null, string? category = null, string? kind = null, CancellationToken cancellationToken = default)
    {
        search = search?.Trim() ?? "";
        category ??= All;
        kind ??= All;
        var rootName = System.IO.Path.GetFileName(RootPath.TrimEnd('\\', '/'));
        var root = new ReviewFolder(string.IsNullOrEmpty(rootName) ? RootPath : rootName, RootPath);
        var matching = new List<ReviewFile>();
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (category.Length != 0 && file.Category != category) continue;
            if (kind == WithoutFindings ? file.Findings.Count != 0 : kind.Length != 0 && !file.Findings.Any(finding => finding.Kind == kind)) continue;
            if (search.Length != 0 && !Matches(file, search)) continue;
            matching.Add(file);
            var folder = root;
            Accumulate(folder, file);
            var parts = file.RelativePath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (!folder.Folders.TryGetValue(parts[i], out var child))
                {
                    var childPath = folder == root ? parts[i] : folder.RelativePath + "\\" + parts[i];
                    folder.Folders[parts[i]] = child = new ReviewFolder(parts[i], childPath);
                }
                folder = child;
                Accumulate(folder, file);
            }
            folder.Files.Add(file);
        }
        return new ProjectReviewResult(root, matching, files.Count, Complete);
    }

    private static void Accumulate(ReviewFolder folder, ReviewFile file)
    {
        folder.Bytes += file.Bytes;
        folder.FileCount++;
        folder.FindingCount += file.Findings.Count;
        if (file.IsPreservedMaterial) { folder.PreservedFileCount++; folder.PreservedBytes += file.Bytes; }
    }
    private static bool Matches(ReviewFile file, string search) => file.RelativePath.Contains(search, StringComparison.OrdinalIgnoreCase) || file.Category.Contains(search, StringComparison.OrdinalIgnoreCase) || file.Findings.Any(finding => finding.Kind.Contains(search, StringComparison.OrdinalIgnoreCase) || FriendlyKind(finding.Kind).Contains(search, StringComparison.OrdinalIgnoreCase) || finding.Reason.Contains(search, StringComparison.OrdinalIgnoreCase) || (finding.Survivor?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false));
    private static string NormalizePath(string path) => path.Replace('/', '\\');
    public static string FriendlyCategory(string category) => category switch
    {
        "Documents / data" => "Documents & data", "Protected configuration" => "Recovery configuration", "Backups" => "Backups & history", "Release leftovers" => "Release preparation", "Generated" => "Generated files & caches", "Dependencies" => "Dependencies", "Archives" => "ZIPs & archives", _ => "Source & other"
    };
    public static string FriendlyKind(string kind) => kind switch
    {
        "Exact duplicate" => "Identical file contents", "Python bytecode cache" => "Python cache", "Retained history" => "Backup / release history", "Matching ZIP inventory" => "Similar ZIP contents (metadata only)", _ => kind
    };
    public static string FormatBytes(long bytes)
    {
        var units = new[] { "B", "KiB", "MiB", "GiB", "TiB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return value.ToString(unit == 0 ? "N0" : "N1", CultureInfo.CurrentCulture) + " " + units[unit];
    }
}

/// <summary>Only an expanded folder's current page has presentation nodes.</summary>
public sealed class ReviewTreeNode : INotifyPropertyChanged
{
    private readonly ReviewFolder? folder;
    private readonly ReviewFile? file;
    private readonly ReviewTreeNode? pageOwner;
    private readonly int pageSize;
    private IReadOnlyList<ReviewFolder>? orderedFolders;
    private int loaded;
    private bool expanded;
    public ObservableCollection<ReviewTreeNode> Children { get; } = new();
    public string Name { get; }
    public string Size { get; }
    public string Secondary { get; }
    public string Glyph => IsFolder ? "▣" : "·";
    public bool IsFolder => folder != null;
    public bool IsMore => pageOwner != null;
    public bool IsPlaceholder { get; }
    public long Bytes => folder?.Bytes ?? file?.Bytes ?? 0;
    public int FileCount => folder?.FileCount ?? (file != null ? 1 : 0);
    public int LoadedChildCount => loaded;
    public int RemainingChildCount => Math.Max(0, (folder?.ChildCount ?? 0) - loaded);
    public bool IsExpanded
    {
        get => expanded;
        set { if (expanded == value) return; expanded = value; if (expanded && folder != null && orderedFolders == null) LoadNextPage(); Changed(); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;

    public ReviewTreeNode(ReviewFolder folder, int pageSize = 250)
    {
        if (pageSize < 1 || pageSize > 5000) throw new ArgumentOutOfRangeException(nameof(pageSize));
        this.folder = folder;
        this.pageSize = pageSize;
        Name = folder.Name;
        Size = ProjectReviewModel.FormatBytes(folder.Bytes);
        Secondary = $"{folder.FileCount:N0} files / {folder.FindingCount:N0} findings" + (folder.PreservedFileCount > 0 ? $" / {folder.PreservedFileCount:N0} preserved documents or recovery files" : "");
        if (folder.ChildCount > 0) Children.Add(new ReviewTreeNode());
    }
    private ReviewTreeNode(ReviewFile file) { this.file = file; Name = file.Name; Size = file.Size; Secondary = file.Category + " / " + file.FindingSummary; }
    private ReviewTreeNode() { IsPlaceholder = true; Name = "Expand to view entries"; Size = ""; Secondary = ""; }
    private ReviewTreeNode(ReviewTreeNode owner) { pageOwner = owner; Name = $"Show next {Math.Min(owner.pageSize, owner.RemainingChildCount):N0} entries ({owner.RemainingChildCount:N0} remaining)"; Size = ""; Secondary = "All entries are included in the folder total."; }

    public void LoadMore() { if (pageOwner != null) pageOwner.LoadNextPage(); else if (folder != null) LoadNextPage(); }
    private void LoadNextPage()
    {
        if (folder == null) return;
        if (orderedFolders == null)
        {
            orderedFolders = folder.Folders.Values.OrderByDescending(child => child.Bytes).ThenBy(child => child.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            Children.Clear();
        }
        else if (Children.Count > 0 && Children[^1].IsMore) Children.RemoveAt(Children.Count - 1);
        var end = Math.Min(loaded + pageSize, folder.ChildCount);
        while (loaded < end)
        {
            // Filter preserves the global size order in each folder's file list.
            // Page directly into it instead of sorting/copying a huge folder on the UI thread.
            Children.Add(loaded < orderedFolders.Count ? new ReviewTreeNode(orderedFolders[loaded], pageSize) : new ReviewTreeNode(folder.Files[loaded - orderedFolders.Count]));
            loaded++;
        }
        if (loaded < folder.ChildCount) Children.Add(new ReviewTreeNode(this));
        Changed(nameof(LoadedChildCount)); Changed(nameof(RemainingChildCount));
    }
    public string Details() => folder?.Details() ?? file?.Details() ?? (IsMore ? "Use Show next entries to display another page. Folder totals already include all matching entries." : "Expand the parent folder to view its contents.");
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
