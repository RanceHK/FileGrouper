using System.Diagnostics;
using FileGrouper.Core;

namespace FileGrouper.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main()
    {
        var tests = new (string Name, Func<Task> Run)[]
        {
            ("GetGroupFolder_MapsAsciiLettersAndHash", () => { TestGetGroupFolder(); return Task.CompletedTask; }),
            ("GroupThousandsOfFiles_MovesAllToExpectedFolders", TestThousandsOfFilesAsync),
            ("CreateEmptyFolders_CreatesAll27Subfolders", TestCreateEmptyFoldersAsync),
            ("ConflictPolicy_Skip_PreservesBothFiles", TestConflictSkipAsync),
            ("ConflictPolicy_Rename_CreatesNumberedCopy", TestConflictRenameAsync),
            ("ConflictPolicy_Overwrite_ReplacesDestination", TestConflictOverwriteAsync),
            ("HiddenFiles_SkippedByDefaultAndIncludedWhenEnabled", TestHiddenFilesAsync),
            ("ExtensionlessFileNamedLikeGroupFolder_HandledCleanly", TestExtensionlessFolderNameCollisionAsync),
            ("UndoAsync_RestoresFilesAndRemovesEmptyFolders", TestUndoAsync),
            ("Cancellation_StopsMidRunAndPreservesMovedHistory", TestCancellationAsync),
        };

        foreach ((string name, Func<Task> run) in tests)
        {
            try
            {
                await run();
                _passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"Test summary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void TestGetGroupFolder()
    {
        AssertEqual("a", FileGrouperService.GetGroupFolder("apple.txt"));
        AssertEqual("a", FileGrouperService.GetGroupFolder("Apple.TXT"));
        AssertEqual("z", FileGrouperService.GetGroupFolder("Zebra.png"));
        AssertEqual("m", FileGrouperService.GetGroupFolder(@"C:\temp\MyDoc.pdf"));

        AssertEqual("#", FileGrouperService.GetGroupFolder("001_photo.jpg"));
        AssertEqual("#", FileGrouperService.GetGroupFolder("9lives.mp3"));
        AssertEqual("#", FileGrouperService.GetGroupFolder("_draft.md"));
        AssertEqual("#", FileGrouperService.GetGroupFolder(".gitignore"));
        AssertEqual("#", FileGrouperService.GetGroupFolder("-notes.txt"));
        AssertEqual("#", FileGrouperService.GetGroupFolder("中文檔案.txt"));
        AssertEqual("#", FileGrouperService.GetGroupFolder("über.txt"));
    }

    private static async Task TestThousandsOfFilesAsync()
    {
        using var temp = new TempDir();
        // Create 3,100 files spanning a-z and # plus an existing unrelated subfolder
        Directory.CreateDirectory(Path.Combine(temp.Path, "existing_dir"));
        File.WriteAllText(Path.Combine(temp.Path, "existing_dir", "nested.txt"), "keep");

        int totalToCreate = 3100;
        for (int i = 0; i < totalToCreate; i++)
        {
            char prefix = (i % 31) switch
            {
                < 26 => (char)((i % 2 == 0 ? 'a' : 'A') + (i % 26)),
                26 => (char)('0' + (i % 10)),
                27 => '_',
                28 => '-',
                29 => '.',
                _ => '9'
            };

            string fileName = $"{prefix}file_{i:D4}.txt";
            File.WriteAllText(Path.Combine(temp.Path, fileName), "data");
        }

        var service = new FileGrouperService();
        GroupingScanResult scan = service.ScanFolder(temp.Path);
        AssertEqual(totalToCreate, scan.TotalFiles);
        AssertEqual(27, scan.GroupSummaries.Count);

        var sw = Stopwatch.StartNew();
        GroupingExecutionResult exec = await service.ExecuteAsync(scan);
        sw.Stop();

        AssertEqual(totalToCreate, exec.MovedCount);
        AssertEqual(0, exec.SkippedCount);
        AssertEqual(0, exec.ErrorCount);
        AssertTrue(!exec.WasCancelled, "Should not be cancelled.");

        // Root should have 0 top-level files remaining
        AssertEqual(0, Directory.GetFiles(temp.Path, "*", SearchOption.TopDirectoryOnly).Length);
        // Existing subfolder should remain untouched
        AssertTrue(File.Exists(Path.Combine(temp.Path, "existing_dir", "nested.txt")), "Existing subfolder file must remain untouched.");
        // Sample checks in a, z, #
        AssertTrue(File.Exists(Path.Combine(temp.Path, "a", "afile_0000.txt")), "Expected afile_0000.txt in a/");
        AssertTrue(File.Exists(Path.Combine(temp.Path, "z", "Zfile_0025.txt")), "Expected Zfile_0025.txt in z/");
        AssertTrue(File.Exists(Path.Combine(temp.Path, "#", "_file_0027.txt")), "Expected _file_0027.txt in #/");
    }

    private static async Task TestCreateEmptyFoldersAsync()
    {
        using var temp = new TempDir();
        File.WriteAllText(Path.Combine(temp.Path, "alpha.txt"), "1");

        var options = new GroupingOptions { CreateEmptyFolders = true };
        var service = new FileGrouperService();
        GroupingScanResult scan = service.ScanFolder(temp.Path, options);
        AssertEqual(27, scan.GroupSummaries.Count);

        GroupingExecutionResult exec = await service.ExecuteAsync(scan, options);
        AssertEqual(1, exec.MovedCount);

        foreach (string folder in FileGrouperService.AllGroupFolders)
        {
            AssertTrue(Directory.Exists(Path.Combine(temp.Path, folder)), $"Folder '{folder}' should exist.");
        }
    }

    private static async Task TestConflictSkipAsync()
    {
        using var temp = new TempDir();
        Directory.CreateDirectory(Path.Combine(temp.Path, "a"));
        File.WriteAllText(Path.Combine(temp.Path, "a", "alpha.txt"), "existing");
        File.WriteAllText(Path.Combine(temp.Path, "alpha.txt"), "incoming");

        var service = new FileGrouperService();
        var options = new GroupingOptions { ConflictPolicy = FileConflictPolicy.Skip };
        GroupingScanResult scan = service.ScanFolder(temp.Path, options);
        AssertEqual(1, scan.TotalConflicts);

        GroupingExecutionResult exec = await service.ExecuteAsync(scan, options);
        AssertEqual(0, exec.MovedCount);
        AssertEqual(1, exec.SkippedCount);
        AssertEqual("existing", File.ReadAllText(Path.Combine(temp.Path, "a", "alpha.txt")));
        AssertEqual("incoming", File.ReadAllText(Path.Combine(temp.Path, "alpha.txt")));
    }

    private static async Task TestConflictRenameAsync()
    {
        using var temp = new TempDir();
        Directory.CreateDirectory(Path.Combine(temp.Path, "a"));
        File.WriteAllText(Path.Combine(temp.Path, "a", "alpha.txt"), "existing");
        File.WriteAllText(Path.Combine(temp.Path, "a", "alpha (1).txt"), "existing1");
        File.WriteAllText(Path.Combine(temp.Path, "alpha.txt"), "incoming");

        var service = new FileGrouperService();
        var options = new GroupingOptions { ConflictPolicy = FileConflictPolicy.Rename };
        GroupingScanResult scan = service.ScanFolder(temp.Path, options);
        GroupingExecutionResult exec = await service.ExecuteAsync(scan, options);

        AssertEqual(1, exec.MovedCount);
        AssertEqual(0, exec.SkippedCount);
        AssertTrue(!File.Exists(Path.Combine(temp.Path, "alpha.txt")), "Source should be moved.");
        AssertEqual("existing", File.ReadAllText(Path.Combine(temp.Path, "a", "alpha.txt")));
        AssertEqual("existing1", File.ReadAllText(Path.Combine(temp.Path, "a", "alpha (1).txt")));
        AssertEqual("incoming", File.ReadAllText(Path.Combine(temp.Path, "a", "alpha (2).txt")));
    }

    private static async Task TestConflictOverwriteAsync()
    {
        using var temp = new TempDir();
        Directory.CreateDirectory(Path.Combine(temp.Path, "b"));
        File.WriteAllText(Path.Combine(temp.Path, "b", "beta.txt"), "old");
        File.WriteAllText(Path.Combine(temp.Path, "beta.txt"), "new");

        var service = new FileGrouperService();
        var options = new GroupingOptions { ConflictPolicy = FileConflictPolicy.Overwrite };
        GroupingScanResult scan = service.ScanFolder(temp.Path, options);
        GroupingExecutionResult exec = await service.ExecuteAsync(scan, options);

        AssertEqual(1, exec.MovedCount);
        AssertEqual("new", File.ReadAllText(Path.Combine(temp.Path, "b", "beta.txt")));
    }

    private static async Task TestHiddenFilesAsync()
    {
        using var temp = new TempDir();
        string hiddenPath = Path.Combine(temp.Path, "secret.txt");
        File.WriteAllText(hiddenPath, "hidden");
        File.SetAttributes(hiddenPath, File.GetAttributes(hiddenPath) | FileAttributes.Hidden);
        File.WriteAllText(Path.Combine(temp.Path, "visible.txt"), "visible");

        var service = new FileGrouperService();
        GroupingScanResult defaultScan = service.ScanFolder(temp.Path, new GroupingOptions { IncludeHiddenAndSystemFiles = false });
        AssertEqual(1, defaultScan.TotalFiles);

        GroupingScanResult includeScan = service.ScanFolder(temp.Path, new GroupingOptions { IncludeHiddenAndSystemFiles = true });
        AssertEqual(2, includeScan.TotalFiles);
        await Task.CompletedTask;
    }

    private static async Task TestExtensionlessFolderNameCollisionAsync()
    {
        using var temp = new TempDir();
        File.WriteAllText(Path.Combine(temp.Path, "a"), "file named a");
        File.WriteAllText(Path.Combine(temp.Path, "apple.txt"), "apple");

        var service = new FileGrouperService();
        GroupingScanResult scan = service.ScanFolder(temp.Path);
        GroupingExecutionResult exec = await service.ExecuteAsync(scan);

        AssertEqual(2, exec.MovedCount);
        AssertEqual(0, exec.ErrorCount);
        AssertEqual("file named a", File.ReadAllText(Path.Combine(temp.Path, "a", "a")));
        AssertEqual("apple", File.ReadAllText(Path.Combine(temp.Path, "a", "apple.txt")));

        GroupingExecutionResult undo = await service.UndoAsync(exec.MovedFiles);
        AssertEqual(2, undo.MovedCount);
        AssertEqual("file named a", File.ReadAllText(Path.Combine(temp.Path, "a")));
        AssertEqual("apple", File.ReadAllText(Path.Combine(temp.Path, "apple.txt")));
    }

    private static async Task TestUndoAsync()
    {
        using var temp = new TempDir();
        File.WriteAllText(Path.Combine(temp.Path, "cat.txt"), "meow");
        File.WriteAllText(Path.Combine(temp.Path, "123.txt"), "num");

        var service = new FileGrouperService();
        GroupingScanResult scan = service.ScanFolder(temp.Path);
        GroupingExecutionResult exec = await service.ExecuteAsync(scan);
        AssertEqual(2, exec.MovedCount);

        GroupingExecutionResult undo = await service.UndoAsync(exec.MovedFiles);
        AssertEqual(2, undo.MovedCount);
        AssertEqual(0, undo.ErrorCount);
        AssertTrue(File.Exists(Path.Combine(temp.Path, "cat.txt")), "cat.txt restored");
        AssertTrue(File.Exists(Path.Combine(temp.Path, "123.txt")), "123.txt restored");
        AssertTrue(!Directory.Exists(Path.Combine(temp.Path, "c")), "Empty folder c should be removed");
        AssertTrue(!Directory.Exists(Path.Combine(temp.Path, "#")), "Empty folder # should be removed");
    }

    private static async Task TestCancellationAsync()
    {
        using var temp = new TempDir();
        for (int i = 0; i < 300; i++)
        {
            File.WriteAllText(Path.Combine(temp.Path, $"item_{i:D3}.txt"), "x");
        }

        var service = new FileGrouperService();
        GroupingScanResult scan = service.ScanFolder(temp.Path);
        using var cts = new CancellationTokenSource();

        var progress = new InlineProgress<MoveProgress>(p =>
        {
            if (p.ProcessedCount >= 50)
            {
                cts.Cancel();
            }
        });

        GroupingExecutionResult exec = await service.ExecuteAsync(scan, new GroupingOptions(), progress, cts.Token);
        AssertTrue(exec.WasCancelled, "Execution should report cancellation.");
        AssertTrue(exec.MovedCount > 0 && exec.MovedCount < 300, $"Expected partial move, got {exec.MovedCount}");
        AssertEqual(exec.MovedCount, exec.MovedFiles.Count);
    }

    private sealed class InlineProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"Expected '{expected}', but got '{actual}'.");
        }
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "FileGrouperTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
                // Ignore best-effort temp cleanup
            }
        }
    }
}
