namespace FileGrouper.Core;

public enum FileConflictPolicy
{
    Skip = 0,
    Rename = 1,
    Overwrite = 2
}

public sealed record GroupingOptions
{
    public FileConflictPolicy ConflictPolicy { get; init; } = FileConflictPolicy.Skip;
    public bool CreateEmptyFolders { get; init; }
    public bool IncludeHiddenAndSystemFiles { get; init; }
}

public sealed record FileMovePlanItem(
    string SourcePath,
    string FileName,
    string GroupFolder,
    string DestinationDirectory,
    string PlannedDestinationPath,
    long SizeBytes,
    bool DestinationExists);

public sealed record GroupSummaryItem(
    string FolderName,
    int FileCount,
    int ConflictCount,
    long TotalBytes,
    string SampleFiles);

public sealed record GroupingScanResult(
    string RootFolder,
    int TotalFiles,
    int TotalConflicts,
    long TotalBytes,
    IReadOnlyList<GroupSummaryItem> GroupSummaries,
    IReadOnlyList<FileMovePlanItem> PlannedMoves);

public sealed record MoveProgress(
    int ProcessedCount,
    int TotalCount,
    int MovedCount,
    int SkippedCount,
    int ErrorCount,
    string CurrentFileName);

public sealed record MovedFileRecord(
    string OriginalPath,
    string MovedToPath);

public sealed record FileOperationIssue(
    string FileName,
    string Status,
    string Message);

public sealed record GroupingExecutionResult(
    int TotalAttempted,
    int MovedCount,
    int SkippedCount,
    int ErrorCount,
    bool WasCancelled,
    IReadOnlyList<MovedFileRecord> MovedFiles,
    IReadOnlyList<FileOperationIssue> Issues,
    TimeSpan Elapsed);
