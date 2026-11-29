namespace XASweep.Core;

public sealed record StorageDrive(string RootPath, string Name, string DriveType, long? TotalBytes, long? FreeBytes, long? AvailableFreeBytes, long? UsedBytes, bool IsReady, string? Error);
public sealed record StorageFile(string Path, string Name, long Bytes, DateTime LastWriteUtc);
public sealed record StorageDirectory(string Path, string? ParentPath, string Name, long Bytes, long FileCount, int DirectoryCount, long DirectFileBytes, long DirectFileCount, IReadOnlyList<StorageFile> LargestFiles, long OtherFileBytes, long OtherFileCount, bool Complete);
public sealed record StorageScanProgress(long Files, int Directories, long Bytes, string Path);
public sealed record StorageScanOptions(int MaxFiles = 2_000_000, int MaxDirectories = 100_000, int MaxWarnings = 200, int MaxFilesPerDirectory = 20, int MaxLargestFiles = 100, int MaxRetainedFileDetails = 50_000);
public sealed record StorageScanReport(string Root, DateTime StartedUtc, DateTime FinishedUtc, long LogicalBytes, long FileCount, int DirectoryCount, bool Complete, bool Cancelled, bool LimitReached, long SkippedFiles, long SkippedDirectories, IReadOnlyList<string> Warnings, long SuppressedWarnings, IReadOnlyList<StorageDirectory> Directories, IReadOnlyList<StorageFile> LargestFiles, StorageDrive? Drive, bool FileDetailsTruncated);
