using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using FileGrouper.Core;
using Microsoft.Win32;

namespace FileGrouper.App;

public partial class MainWindow : Window
{
    private readonly FileGrouperService _service = new();
    private readonly ObservableCollection<GroupSummaryRow> _previewRows = new();
    private readonly ObservableCollection<FileOperationIssue> _logEntries = new();

    private GroupingScanResult? _currentScan;
    private IReadOnlyList<MovedFileRecord>? _lastMovedFiles;
    private CancellationTokenSource? _activeCts;
    private bool _isBusy;

    public MainWindow()
    {
        InitializeComponent();
        PreviewDataGrid.ItemsSource = _previewRows;
        LogDataGrid.ItemsSource = _logEntries;
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select folder containing files to group",
            Multiselect = false
        };

        string currentPath = FolderPathTextBox.Text.Trim();
        if (Directory.Exists(currentPath))
        {
            dialog.InitialDirectory = currentPath;
        }

        if (dialog.ShowDialog(this) == true)
        {
            FolderPathTextBox.Text = dialog.FolderName;
            _ = ScanCurrentFolderAsync();
        }
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        await ScanCurrentFolderAsync();
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        string path = FolderPathTextBox.Text.Trim();
        if (!Directory.Exists(path))
        {
            MessageBox.Show(this, "Please select an existing folder first.", "Folder Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{path}\"",
            UseShellExecute = true
        });
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (!_isBusy && e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var items = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (items is { Length: > 0 } && Directory.Exists(items[0]))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
                return;
            }
        }

        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (_isBusy || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] items && items.Length > 0 && Directory.Exists(items[0]))
        {
            FolderPathTextBox.Text = items[0];
            _ = ScanCurrentFolderAsync();
        }
    }

    private void FolderPathTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _currentScan = null;
        UpdateButtonStates();
    }

    private void OptionCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && !_isBusy && Directory.Exists(FolderPathTextBox.Text.Trim()) && _currentScan is not null)
        {
            _ = ScanCurrentFolderAsync();
        }
    }

    private async Task ScanCurrentFolderAsync(bool preserveStatusText = false)
    {
        string path = FolderPathTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(path))
        {
            MessageBox.Show(this, "Please enter or browse to a folder path.", "No Folder Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!Directory.Exists(path))
        {
            MessageBox.Show(this, $"Folder does not exist:\n{path}", "Folder Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        GroupingOptions options = ReadOptions();
        string? savedStatus = preserveStatusText ? StatusTextBlock.Text : null;
        SetBusy(true, preserveStatusText ? null : "Scanning folder...");
        OperationProgressBar.IsIndeterminate = true;
        _activeCts = new CancellationTokenSource();

        try
        {
            CancellationToken ct = _activeCts.Token;
            GroupingScanResult scan = await Task.Run(() => _service.ScanFolder(path, options, ct), ct);

            _currentScan = scan;
            _previewRows.Clear();
            foreach (GroupSummaryItem item in scan.GroupSummaries)
            {
                _previewRows.Add(new GroupSummaryRow(item));
            }

            if (!preserveStatusText)
            {
                MainTabControl.SelectedIndex = 0;
                StatusTextBlock.Text = $"Scan complete: {scan.TotalFiles:N0} files ready to group.";
            }
            else if (savedStatus is not null)
            {
                StatusTextBlock.Text = savedStatus;
            }

            SummaryStatsTextBlock.Text =
                $"Target: {scan.RootFolder}  |  Files: {scan.TotalFiles:N0} ({FormatBytes(scan.TotalBytes)})  |  Subfolders: {scan.GroupSummaries.Count}  |  Existing name conflicts: {scan.TotalConflicts:N0}";
        }
        catch (OperationCanceledException)
        {
            StatusTextBlock.Text = "Scan cancelled.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to scan folder:\n{ex.Message}", "Scan Error", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusTextBlock.Text = "Scan failed.";
        }
        finally
        {
            OperationProgressBar.IsIndeterminate = false;
            OperationProgressBar.Value = 0;
            _activeCts?.Dispose();
            _activeCts = null;
            SetBusy(false);
        }
    }

    private async void MoveFilesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentScan is null)
        {
            return;
        }

        GroupingOptions options = ReadOptions();
        int fileCount = _currentScan.TotalFiles;
        int folderCount = _currentScan.GroupSummaries.Count;

        if (fileCount == 0 && !options.CreateEmptyFolders)
        {
            MessageBox.Show(this, "There are no top-level files to move in this folder.", "Nothing to Move", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string confirmMessage =
            $"Move {fileCount:N0} file(s) into {folderCount} subfolder(s) (a-z and #) inside:\n{_currentScan.RootFolder}\n\n" +
            $"Conflict policy: {options.ConflictPolicy}\n" +
            $"Detected conflicts: {_currentScan.TotalConflicts:N0}\n\n" +
            "Proceed?";

        if (MessageBox.Show(this, confirmMessage, "Confirm Group & Move", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        SetBusy(true, "Moving files...");
        OperationProgressBar.Maximum = Math.Max(1, fileCount);
        OperationProgressBar.Value = 0;
        _logEntries.Clear();
        _activeCts = new CancellationTokenSource();

        var progress = new Progress<MoveProgress>(p =>
        {
            OperationProgressBar.Value = p.ProcessedCount;
            StatusTextBlock.Text = $"Moving {p.ProcessedCount:N0} / {p.TotalCount:N0} (Moved: {p.MovedCount:N0}, Skipped: {p.SkippedCount:N0}, Errors: {p.ErrorCount:N0}) — {p.CurrentFileName}";
        });

        try
        {
            GroupingExecutionResult result = await _service.ExecuteAsync(_currentScan, options, progress, _activeCts.Token);

            _lastMovedFiles = result.MovedFiles.Count > 0 ? result.MovedFiles : _lastMovedFiles;

            _logEntries.Add(new FileOperationIssue(
                "Summary",
                result.WasCancelled ? "Cancelled" : "Completed",
                $"Moved {result.MovedCount:N0}, Skipped {result.SkippedCount:N0}, Errors {result.ErrorCount:N0} in {result.Elapsed.TotalSeconds:F2}s."));

            foreach (FileOperationIssue issue in result.Issues.Take(2000))
            {
                _logEntries.Add(issue);
            }

            if (result.Issues.Count > 2000)
            {
                _logEntries.Add(new FileOperationIssue("...", "Truncated", $"Showing first 2,000 of {result.Issues.Count:N0} issues."));
            }

            StatusTextBlock.Text = result.WasCancelled
                ? $"Cancelled after {result.TotalAttempted:N0} files. Moved: {result.MovedCount:N0}, Skipped: {result.SkippedCount:N0}, Errors: {result.ErrorCount:N0}."
                : $"Done! Moved {result.MovedCount:N0} files in {result.Elapsed.TotalSeconds:F2}s (Skipped: {result.SkippedCount:N0}, Errors: {result.ErrorCount:N0}).";

            if (result.Issues.Count > 0)
            {
                MainTabControl.SelectedIndex = 1;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Unexpected error during move:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusTextBlock.Text = "Move failed.";
        }
        finally
        {
            _activeCts?.Dispose();
            _activeCts = null;
            SetBusy(false);
        }

        // Refresh scan preview so counts reflect remaining files
        await ScanCurrentFolderAsync(preserveStatusText: true);
    }

    private async void UndoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastMovedFiles is null || _lastMovedFiles.Count == 0)
        {
            return;
        }

        if (MessageBox.Show(
                this,
                $"Restore {_lastMovedFiles.Count:N0} moved file(s) back to their original locations and remove empty subfolders?",
                "Confirm Undo",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        IReadOnlyList<MovedFileRecord> toRestore = _lastMovedFiles;
        SetBusy(true, "Undoing last move...");
        OperationProgressBar.Maximum = Math.Max(1, toRestore.Count);
        OperationProgressBar.Value = 0;
        _logEntries.Clear();
        _activeCts = new CancellationTokenSource();

        var progress = new Progress<MoveProgress>(p =>
        {
            OperationProgressBar.Value = p.ProcessedCount;
            StatusTextBlock.Text = $"Restoring {p.ProcessedCount:N0} / {p.TotalCount:N0} — {p.CurrentFileName}";
        });

        try
        {
            GroupingExecutionResult result = await _service.UndoAsync(toRestore, progress, _activeCts.Token);
            _lastMovedFiles = null;

            _logEntries.Add(new FileOperationIssue(
                "Undo",
                result.WasCancelled ? "Cancelled" : "Completed",
                $"Restored {result.MovedCount:N0}, Skipped {result.SkippedCount:N0}, Errors {result.ErrorCount:N0} in {result.Elapsed.TotalSeconds:F2}s."));

            foreach (FileOperationIssue issue in result.Issues.Take(2000))
            {
                _logEntries.Add(issue);
            }

            StatusTextBlock.Text = $"Undo complete: restored {result.MovedCount:N0} file(s).";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Undo failed:\n{ex.Message}", "Undo Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _activeCts?.Dispose();
            _activeCts = null;
            SetBusy(false);
        }

        await ScanCurrentFolderAsync(preserveStatusText: true);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _activeCts?.Cancel();
        CancelButton.IsEnabled = false;
        StatusTextBlock.Text = "Cancelling...";
    }

    private GroupingOptions ReadOptions()
    {
        var policy = FileConflictPolicy.Skip;
        if (ConflictPolicyComboBox.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            policy = tag switch
            {
                "Rename" => FileConflictPolicy.Rename,
                "Overwrite" => FileConflictPolicy.Overwrite,
                _ => FileConflictPolicy.Skip
            };
        }

        return new GroupingOptions
        {
            ConflictPolicy = policy,
            CreateEmptyFolders = CreateEmptyFoldersCheckBox.IsChecked == true,
            IncludeHiddenAndSystemFiles = IncludeHiddenCheckBox.IsChecked == true
        };
    }

    private void SetBusy(bool busy, string? status = null)
    {
        _isBusy = busy;
        if (status is not null)
        {
            StatusTextBlock.Text = status;
        }
        UpdateButtonStates();
    }

    private void UpdateButtonStates()
    {
        FolderPathTextBox.IsEnabled = !_isBusy;
        BrowseButton.IsEnabled = !_isBusy;
        ScanButton.IsEnabled = !_isBusy;
        OpenFolderButton.IsEnabled = !_isBusy && Directory.Exists(FolderPathTextBox.Text.Trim());
        ConflictPolicyComboBox.IsEnabled = !_isBusy;
        CreateEmptyFoldersCheckBox.IsEnabled = !_isBusy;
        IncludeHiddenCheckBox.IsEnabled = !_isBusy;

        CancelButton.IsEnabled = _isBusy;
        UndoButton.IsEnabled = !_isBusy && _lastMovedFiles is { Count: > 0 };

        bool canMove = !_isBusy && _currentScan is not null &&
                       (_currentScan.TotalFiles > 0 || CreateEmptyFoldersCheckBox.IsChecked == true);
        MoveFilesButton.IsEnabled = canMove;
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unitIndex = 0;
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return unitIndex == 0 ? $"{value:0} {units[unitIndex]}" : $"{value:0.##} {units[unitIndex]}";
    }

    private sealed class GroupSummaryRow
    {
        public GroupSummaryRow(GroupSummaryItem item)
        {
            FolderName = item.FolderName;
            FileCountDisplay = item.FileCount.ToString("N0");
            ConflictCountDisplay = item.ConflictCount > 0 ? item.ConflictCount.ToString("N0") : "-";
            SizeDisplay = FormatBytes(item.TotalBytes);
            SampleFiles = item.SampleFiles;
        }

        public string FolderName { get; }
        public string FileCountDisplay { get; }
        public string ConflictCountDisplay { get; }
        public string SizeDisplay { get; }
        public string SampleFiles { get; }
    }
}
