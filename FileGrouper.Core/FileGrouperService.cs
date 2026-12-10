using System.Diagnostics;

namespace FileGrouper.Core;

/// <summary>
/// Scans a directory and groups top-level files into subfolders named a-z and #.
/// </summary>
public sealed class FileGrouperService
{
    private static readonly string[] AllFolderNames = BuildAllFolderNames();

    public static IReadOnlyList<string> AllGroupFolders => AllFolderNames;

    private static string[] BuildAllFolderNames()
    {
        var folders = new string[27];
        for (int i = 0; i < 26; i++)
        {
            folders[i] = ((char)('a' + i)).ToString();
        }
        folders[26] = "#";
        return folders;
    }

    /// <summary>
    /// Determines the target subfolder name ("a"-"z" or "#") for a file name.
    /// </summary>
    public static string GetGroupFolder(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentException("File name cannot be empty.", nameof(fileName));
        }

        string nameOnly = Path.GetFileName(fileName);
        if (string.IsNullOrEmpty(nameOnly))
        {
            throw new ArgumentException("File name cannot be empty.", nameof(fileName));
        }

        char firstChar = nameOnly[0];
        return char.IsAsciiLetter(firstChar)
            ? char.ToLowerInvariant(firstChar).ToString()
            : "#";
    }

    /// <summary>
    /// Scans top-level files in <paramref name="rootFolder"/> and builds a move plan without modifying any files.
    /// </summary>
    public GroupingScanResult ScanFolder(
        string rootFolder,
        GroupingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rootFolder))
        {
            throw new ArgumentException("Folder path cannot be empty.", nameof(rootFolder));
        }

        string normalizedRoot = Path.GetFullPath(rootFolder.Trim());
        var rootDirectory = new DirectoryInfo(normalizedRoot);
        if (!rootDirectory.Exists)
        {
            throw new DirectoryNotFoundException($"Folder not found: {normalizedRoot}");
        }

        options ??= new GroupingOptions();

        var plannedMoves = new List<FileMovePlanItem>();
        var bucketFiles = new Dictionary<string, List<FileMovePlanItem>>(StringComparer.Ordinal);
        long totalBytes = 0;
        int totalConflicts = 0;

        foreach (FileInfo fileInfo in rootDirectory.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!options.IncludeHiddenAndSystemFiles &&
                (fileInfo.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
            {
                continue;
            }

            string groupFolder = GetGroupFolder(fileInfo.Name);
            string destinationDir = Path.Combine(normalizedRoot, groupFolder);
            string plannedDestPath = Path.Combine(destinationDir, fileInfo.Name);
            bool destinationExists = File.Exists(plannedDestPath);

            var planItem = new FileMovePlanItem(
                SourcePath: fileInfo.FullName,
                FileName: fileInfo.Name,
                GroupFolder: groupFolder,
                DestinationDirectory: destinationDir,
                PlannedDestinationPath: plannedDestPath,
                SizeBytes: fileInfo.Length,
                DestinationExists: destinationExists);

            plannedMoves.Add(planItem);
            totalBytes += fileInfo.Length;
            if (destinationExists)
            {
                totalConflicts++;
            }

            if (!bucketFiles.TryGetValue(groupFolder, out List<FileMovePlanItem>? list))
            {
                list = new List<FileMovePlanItem>();
                bucketFiles[groupFolder] = list;
            }
            list.Add(planItem);
        }

        var summaries = new List<GroupSummaryItem>();
        foreach (string folderName in AllFolderNames)
        {
            if (bucketFiles.TryGetValue(folderName, out List<FileMovePlanItem>? items))
            {
                int conflicts = 0;
                long bucketBytes = 0;
                foreach (FileMovePlanItem item in items)
                {
                    bucketBytes += item.SizeBytes;
                    if (item.DestinationExists)
                    {
                        conflicts++;
                    }
                }

                string sample = string.Join(", ", items.Take(3).Select(i => i.FileName));
                if (items.Count > 3)
                {
                    sample += $", +{items.Count - 3} more";
                }

                summaries.Add(new GroupSummaryItem(
                    FolderName: folderName,
                    FileCount: items.Count,
                    ConflictCount: conflicts,
                    TotalBytes: bucketBytes,
                    SampleFiles: sample));
            }
            else if (options.CreateEmptyFolders)
            {
                summaries.Add(new GroupSummaryItem(
                    FolderName: folderName,
                    FileCount: 0,
                    ConflictCount: 0,
                    TotalBytes: 0,
                    SampleFiles: "(empty folder will be created)"));
            }
        }

        return new GroupingScanResult(
            RootFolder: normalizedRoot,
            TotalFiles: plannedMoves.Count,
            TotalConflicts: totalConflicts,
            TotalBytes: totalBytes,
            GroupSummaries: summaries,
            PlannedMoves: plannedMoves);
    }

    /// <summary>
    /// Executes a previously scanned move plan asynchronously.
    /// </summary>
    public Task<GroupingExecutionResult> ExecuteAsync(
        GroupingScanResult scanResult,
        GroupingOptions? options = null,
        IProgress<MoveProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scanResult);
        options ??= new GroupingOptions();

        return Task.Run(() =>
        {
            var stopwatch = Stopwatch.StartNew();
            var movedFiles = new List<MovedFileRecord>();
            var issues = new List<FileOperationIssue>();
            var createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int moved = 0;
            int skipped = 0;
            int errors = 0;
            int processed = 0;
            bool wasCancelled = false;

            if (options.CreateEmptyFolders)
            {
                foreach (string folderName in AllFolderNames)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        wasCancelled = true;
                        break;
                    }

                    string dirPath = Path.Combine(scanResult.RootFolder, folderName);
                    if (!File.Exists(dirPath))
                    {
                        Directory.CreateDirectory(dirPath);
                        createdDirs.Add(dirPath);
                    }
                }
            }

            // Order items so any extensionless file colliding with a target folder name (e.g., "a")
            // is moved out of the way before other files in that group try to create folder "a".
            List<FileMovePlanItem> orderedMoves = scanResult.PlannedMoves
                .OrderByDescending(m => string.Equals(m.SourcePath, m.DestinationDirectory, StringComparison.OrdinalIgnoreCase))
                .ToList();

            int total = orderedMoves.Count;

            foreach (FileMovePlanItem item in orderedMoves)
            {
                if (wasCancelled || cancellationToken.IsCancellationRequested)
                {
                    wasCancelled = true;
                    break;
                }

                try
                {
                    string sourceToMove = item.SourcePath;
                    string? tempPath = null;

                    if (!File.Exists(sourceToMove))
                    {
                        errors++;
                        issues.Add(new FileOperationIssue(item.FileName, "Error", "Source file no longer exists."));
                    }
                    else
                    {
                        // Edge case: an extensionless file in root has the exact name of the target folder (e.g. "a" or "#").
                        if (string.Equals(sourceToMove, item.DestinationDirectory, StringComparison.OrdinalIgnoreCase))
                        {
                            tempPath = Path.Combine(
                                scanResult.RootFolder,
                                $".fg_tmp_{Guid.NewGuid():N}_{item.FileName}");
                            File.Move(sourceToMove, tempPath);
                            sourceToMove = tempPath;
                        }

                        if (!createdDirs.Contains(item.DestinationDirectory))
                        {
                            Directory.CreateDirectory(item.DestinationDirectory);
                            createdDirs.Add(item.DestinationDirectory);
                        }

                        string targetPath = item.PlannedDestinationPath;
                        bool exists = File.Exists(targetPath);

                        if (exists && options.ConflictPolicy == FileConflictPolicy.Skip)
                        {
                            if (tempPath is not null)
                            {
                                // Restore original path if we temporarily moved it
                                File.Move(tempPath, item.SourcePath);
                            }

                            skipped++;
                            issues.Add(new FileOperationIssue(item.FileName, "Skipped", $"Already exists in '{item.GroupFolder}\\'."));
                        }
                        else if (exists && options.ConflictPolicy == FileConflictPolicy.Rename)
                        {
                            targetPath = GetUniqueDestinationPath(targetPath);
                            File.Move(sourceToMove, targetPath);
                            moved++;
                            movedFiles.Add(new MovedFileRecord(item.SourcePath, targetPath));
                        }
                        else
                        {
                            File.Move(sourceToMove, targetPath, overwrite: options.ConflictPolicy == FileConflictPolicy.Overwrite);
                            moved++;
                            movedFiles.Add(new MovedFileRecord(item.SourcePath, targetPath));
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    errors++;
                    issues.Add(new FileOperationIssue(item.FileName, "Error", ex.Message));
                }

                processed++;
                if (progress is not null && (processed % 25 == 0 || processed == total))
                {
                    progress.Report(new MoveProgress(processed, total, moved, skipped, errors, item.FileName));
                }
            }

            stopwatch.Stop();
            return new GroupingExecutionResult(
                TotalAttempted: processed,
                MovedCount: moved,
                SkippedCount: skipped,
                ErrorCount: errors,
                WasCancelled: wasCancelled,
                MovedFiles: movedFiles,
                Issues: issues,
                Elapsed: stopwatch.Elapsed);
        });
    }

    /// <summary>
    /// Reverts a previous grouping run by moving files back to their original paths and removing empty created subfolders.
    /// </summary>
    public Task<GroupingExecutionResult> UndoAsync(
        IReadOnlyList<MovedFileRecord> movedFiles,
        IProgress<MoveProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(movedFiles);

        return Task.Run(() =>
        {
            var stopwatch = Stopwatch.StartNew();
            var remainingOrReverted = new List<MovedFileRecord>();
            var issues = new List<FileOperationIssue>();
            var touchedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int movedBack = 0;
            int skipped = 0;
            int errors = 0;
            int processed = 0;
            bool wasCancelled = false;
            int total = movedFiles.Count;

            // Reverse order so any edge-case dependencies unwind cleanly.
            for (int i = movedFiles.Count - 1; i >= 0; i--)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    wasCancelled = true;
                    break;
                }

                MovedFileRecord record = movedFiles[i];
                string fileName = Path.GetFileName(record.OriginalPath);

                try
                {
                    string? parentDir = Path.GetDirectoryName(record.MovedToPath);
                    if (!string.IsNullOrEmpty(parentDir))
                    {
                        touchedFolders.Add(parentDir);
                    }

                    if (!File.Exists(record.MovedToPath))
                    {
                        skipped++;
                        issues.Add(new FileOperationIssue(fileName, "Skipped", "Moved file was not found at destination."));
                    }
                    else if (File.Exists(record.OriginalPath))
                    {
                        skipped++;
                        issues.Add(new FileOperationIssue(fileName, "Skipped", "A file already exists at the original path."));
                    }
                    else
                    {
                        // Handle edge case where OriginalPath has same name as parent folder (extensionless file "a")
                        if (string.Equals(record.OriginalPath, parentDir, StringComparison.OrdinalIgnoreCase))
                        {
                            string rootDir = Path.GetDirectoryName(record.OriginalPath)!;
                            string tempPath = Path.Combine(rootDir, $".fg_undo_{Guid.NewGuid():N}_{fileName}");
                            File.Move(record.MovedToPath, tempPath);
                            TryDeleteIfEmpty(parentDir);
                            File.Move(tempPath, record.OriginalPath);
                        }
                        else
                        {
                            File.Move(record.MovedToPath, record.OriginalPath);
                        }

                        movedBack++;
                        remainingOrReverted.Add(record);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors++;
                    issues.Add(new FileOperationIssue(fileName, "Error", ex.Message));
                }

                processed++;
                if (progress is not null && (processed % 25 == 0 || processed == total))
                {
                    progress.Report(new MoveProgress(processed, total, movedBack, skipped, errors, fileName));
                }
            }

            foreach (string folder in touchedFolders)
            {
                TryDeleteIfEmpty(folder);
            }

            stopwatch.Stop();
            return new GroupingExecutionResult(
                TotalAttempted: processed,
                MovedCount: movedBack,
                SkippedCount: skipped,
                ErrorCount: errors,
                WasCancelled: wasCancelled,
                MovedFiles: remainingOrReverted,
                Issues: issues,
                Elapsed: stopwatch.Elapsed);
        });
    }

    private static string GetUniqueDestinationPath(string desiredPath)
    {
        string directory = Path.GetDirectoryName(desiredPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(desiredPath);
        string extension = Path.GetExtension(desiredPath);

        int counter = 1;
        string candidate;
        do
        {
            candidate = Path.Combine(directory, $"{stem} ({counter}){extension}");
            counter++;
        } while (File.Exists(candidate));

        return candidate;
    }

    private static void TryDeleteIfEmpty(string? directoryPath)
    {
        if (string.IsNullOrEmpty(directoryPath) || !Directory.Exists(directoryPath))
        {
            return;
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(directoryPath).Any())
            {
                Directory.Delete(directoryPath, recursive: false);
            }
        }
        catch (IOException)
        {
            // Ignore cleanup failure if folder is in use or non-empty
        }
        catch (UnauthorizedAccessException)
        {
            // Ignore cleanup failure
        }
    }
}
