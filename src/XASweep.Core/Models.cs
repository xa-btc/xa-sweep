namespace XASweep.Core;

public sealed record FileEntry(string Path, string RelativePath, long Bytes, DateTime LastWriteUtc, string Category, string Git, string? Hash = null);
public sealed record Finding(string Path, long Bytes, string Kind, string Reason, bool CanRecycle, string? Survivor, string? Hash, DateTime LastWriteUtc);
public sealed record ScriptFinding(string Path, int Line, string Kind, string Evidence, string Advice);
public sealed record FolderUsage(string Path, long Bytes, int Files);
public sealed record ScanReport(string Root, DateTime StartedUtc, DateTime FinishedUtc, long TotalBytes, int FileCount, bool Complete, List<string> Warnings, List<FileEntry> Files, List<Finding> Findings, List<ScriptFinding> ScriptFindings, List<FolderUsage> Folders)
{
    public long EligibleBytes => Findings.Where(f => f.CanRecycle).Sum(f => f.Bytes);
    public long ReviewBytes
    {
        get
        {
            var paths = Findings.Select(finding => finding.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Files.Where(file => paths.Contains(file.Path)).DistinctBy(file => file.Path, StringComparer.OrdinalIgnoreCase).Sum(file => file.Bytes);
        }
    }
}
public sealed record ScanOptions(int MaxFiles = 500000, long MaxHashBytes = 20L * 1024 * 1024 * 1024, int MinimumAgeDays = 7, int MaxDirectories = 100000, int MaxWarnings = 200, int MaxScriptFiles = 500, long MaxScriptBytes = 20L * 1024 * 1024, int MaxScriptFindings = 5000, int MaxArchives = 200);
public sealed record ScanProgress(int Files, long Bytes, string Stage, string Path);
public sealed record ProjectLocation(string Path, string Markers);
public sealed record CleanupItem(string Path, long Bytes, DateTime LastWriteUtc, string Hash, string Kind, string? Survivor);
public sealed record CleanupPlan(string Id, string Root, DateTime CreatedUtc, List<CleanupItem> Items)
{
    public long Bytes => Items.Sum(f => f.Bytes);
    public string Phrase => $"RECYCLE {Items.Count}";
}
public sealed record CleanupOutcome(string Path, string Status, string Detail);
