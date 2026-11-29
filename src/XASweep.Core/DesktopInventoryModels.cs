namespace XASweep.Core;

public sealed record DesktopSnapshot<T>(DateTime CapturedUtc, IReadOnlyList<T> Items, IReadOnlyList<string> Warnings, bool Complete);
public interface IDesktopInventory
{
    Task<DesktopSnapshot<InstalledApplication>> ReadApplicationsAsync(CancellationToken cancellationToken = default);
    Task<DesktopSnapshot<RunningProcess>> ReadProcessesAsync(CancellationToken cancellationToken = default);
    Task<DesktopSnapshot<DesktopLocationReview>> ReadDesktopAsync(CancellationToken cancellationToken = default);
}
public sealed record InstalledApplication(string Id, string Name, string Publisher, string Version, string? InstallLocation,
    long? EstimatedBytes, string Source, bool UninstallAvailable, bool SystemComponent, string Notes);
public sealed record RunningProcess(int ProcessId, string Name, string? ExecutablePath, long? WorkingSetBytes,
    double? CpuPercent, DateTime? StartedUtc, string Status);
public sealed record DesktopLocationReview(string Name, string Path, long? Files, long? Bytes, long? OlderThan30Days,
    long? ProtectedFiles, bool Complete, string Classification, string Recommendation);
public sealed record DesktopReviewTarget(string Name, string Path, string Classification, string Recommendation);
public sealed record DesktopInventoryLimits(int MaximumApplications = 5000, int MaximumProcesses = 4096,
    int MaximumFiles = 40000, int MaximumDepth = 20, int MaximumSeconds = 15, int CpuSampleMilliseconds = 400);

/// <summary>Registry metadata only. Uninstall commands are reduced to availability and are never returned or invoked.</summary>
public sealed record ApplicationRegistration(string Id, string? Name, string? Publisher, string? Version,
    string? InstallLocation, object? EstimatedKilobytes, string Source, bool UninstallAvailable, bool SystemComponent);
