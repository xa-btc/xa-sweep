namespace XASweep.Control;

public enum SweepAction
{
    GetState, GetProjects, ImportDevHub, AddManualProject, SelectProject,
    StartScan, GetScan, GetFindings, CancelScan, ExportReport, OpenCleanupReview,
    ShowApp, ShutdownApp, GetDrives, StartStorageScan, GetStorageScan, GetStorageChildren,
    CancelStorageScan, ShowPage, RefreshDesktop
}

/// <summary>Only the fields documented for a route are accepted by the host.</summary>
public sealed record SweepRequest
{
    public string? ProjectId { get; init; }
    public string? OperationId { get; init; }
    public string? Name { get; init; }
    public string? Path { get; init; }
    public int Offset { get; init; }
    public int Limit { get; init; } = 100;
    public int[]? FindingIndexes { get; init; }
}

/// <summary>The application owns state and scan handles. Long operations must start and return promptly.</summary>
public interface ISweepControl
{
    Task<object?> ExecuteAsync(SweepAction action, SweepRequest request, CancellationToken cancellationToken);
}

public sealed class SweepControlException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode is >= 400 and <= 499 ? statusCode : 400;
    public string Code { get; } = code;
}

public sealed record SweepRendezvous(
    int SchemaVersion, string ApiVersion, string Origin, int ProcessId, string ProcessPath,
    DateTime ProcessStartUtc, string InstanceId, string BearerToken, DateTime CreatedUtc);
