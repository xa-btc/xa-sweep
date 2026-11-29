namespace XASweep.Core;

public interface IRecycler { void Recycle(string path); }

/// <summary>Compatibility boundary for historical callers. Production cleanup is disabled before any filesystem work.</summary>
public sealed class CleanupService
{
    private const string Disabled = "XA Sweep is read-only. Cleanup planning, recycling, and deletion are disabled.";
    public CleanupService(IRecycler recycler, string auditDirectory)
    {
        ArgumentNullException.ThrowIfNull(recycler);
        ArgumentNullException.ThrowIfNull(auditDirectory);
    }

    public CleanupPlan Prepare(ScanReport report, IEnumerable<string> selected) => throw new NotSupportedException(Disabled);
    public List<CleanupOutcome> Execute(CleanupPlan plan, bool reviewedPaths, bool understandsRecycleBin, string phrase, CancellationToken cancellation = default) => throw new NotSupportedException(Disabled);
    public static void Validate(string root, CleanupItem item) => throw new NotSupportedException(Disabled);
    public static void WriteAudit(FileStream stream, object record) => throw new NotSupportedException(Disabled);
}
