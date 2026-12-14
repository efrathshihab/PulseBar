using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PulseBar.Models;
using PulseBar.Services.Cleaner;
using PulseBar.Utilities;

namespace PulseBar.ViewModels;

/// <summary>
/// The Clean tab: scan (preview, deletes nothing), choose sections, clean the chosen ones.
/// A clean always works on the latest scan; afterwards a new scan is needed.
/// </summary>
public sealed partial class CleanViewModel : ObservableObject, IDisposable
{
    private readonly CleanerService? _service;
    private readonly Dispatcher _dispatcher;
    private CleanScanResult? _scan;
    private CancellationTokenSource? _cts;
    private Task? _running;
    private bool _disposed;

    /// <param name="service">Null when the cleaner couldn't start: the tab shows "N/A".</param>
    public CleanViewModel(CleanerService? service, Dispatcher dispatcher)
    {
        _service = service;
        _dispatcher = dispatcher;
        RefreshFreeSpace();
    }

    public bool IsAvailable => _service is not null;

    public ObservableCollection<CleanSectionViewModel> Sections { get; } = [];

    /// <summary>e.g. "C:\ · 120 GB free".</summary>
    [ObservableProperty]
    public partial string FreeSpaceText { get; private set; } = "N/A";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand), nameof(CancelCommand))]
    public partial bool IsBusy { get; private set; }

    public bool IsIdle => !IsBusy;

    [ObservableProperty]
    public partial bool IsCleaning { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; } = "";

    /// <summary>0 to 100 while cleaning; the scan shows an indeterminate bar.</summary>
    [ObservableProperty]
    public partial double ProgressValue { get; private set; }

    [ObservableProperty]
    public partial bool IsProgressIndeterminate { get; private set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanClean))]
    public partial bool HasScan { get; private set; }

    /// <summary>"12.3 GB in 456 items found", after a scan.</summary>
    [ObservableProperty]
    public partial string ScanSummaryText { get; private set; } = "";

    /// <summary>Problems that disabled a whole target, one per line.</summary>
    [ObservableProperty]
    public partial string WarningsText { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanClean))]
    public partial ulong SelectedBytes { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanClean))]
    public partial int SelectedItems { get; private set; }

    public string SelectedBytesText => ByteFormatter.Format(SelectedBytes);

    /// <summary>Clean selected is enabled only after a scan, with something chosen, while nothing runs.</summary>
    public bool CanClean => HasScan && !IsBusy && SelectedItems > 0;

    [ObservableProperty]
    public partial string ErrorText { get; private set; } = "";

    // ---- The summary after a clean ----

    [ObservableProperty]
    public partial bool HasResult { get; private set; }

    [ObservableProperty]
    public partial string ResultTitle { get; private set; } = "";

    [ObservableProperty]
    public partial string ResultFreeSpaceText { get; private set; } = "";

    [ObservableProperty]
    public partial string ResultSkippedText { get; private set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenLogCommand))]
    public partial string? LogPath { get; private set; }

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanClean));

    partial void OnSelectedBytesChanged(ulong value) => OnPropertyChanged(nameof(SelectedBytesText));

    /// <summary>Called when the tab is shown, so the header is current.</summary>
    public void RefreshFreeSpace()
    {
        if (_service is null)
        {
            FreeSpaceText = "Storage cleaner unavailable (N/A)";
            return;
        }

        ulong? free = CleanerService.GetSystemDriveFreeBytes();
        string drive = _service.Paths.SystemDriveRoot;
        FreeSpaceText = free is { } bytes ? $"{drive} · {ByteFormatter.Format(bytes)} free" : $"{drive} · free space N/A";
    }

    private bool CanScan => IsAvailable && !IsBusy;

    /// <summary>Preview only: lists what a clean would remove. Deletes nothing.</summary>
    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task ScanAsync()
    {
        if (_service is null)
        {
            return;
        }

        ClearScan();
        HasResult = false;
        ErrorText = "";
        IsProgressIndeterminate = true;
        StatusText = "Scanning…";
        var cts = Begin();
        var progress = new Progress<CleanProgress>(p => StatusText = p.Status);

        try
        {
            var task = _service.ScanAsync(progress, cts.Token);
            _running = task;
            var scan = await task;
            ShowScan(scan);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Scan cancelled";
        }
        catch (Exception ex)
        {
            ErrorText = $"Scan failed: {ex.Message}";
            Log.Info($"Cleaner: scan failed | {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            End(cts);
        }
    }

    /// <summary>
    /// Deletes the chosen sections of the latest scan. The page asks for confirmation first.
    /// Every item is checked again right before it is deleted.
    /// </summary>
    public async Task CleanSelectedAsync()
    {
        if (_service is null || _scan is not { } scan || !CanClean)
        {
            return;
        }

        var ids = Sections.Where(s => s.IsSelected && s.HasItems).Select(s => s.Id).ToList();
        ErrorText = "";
        IsProgressIndeterminate = false;
        ProgressValue = 0;
        StatusText = "Cleaning…";
        IsCleaning = true;
        var cts = Begin();
        var progress = new Progress<CleanProgress>(p =>
        {
            StatusText = p.Status;
            ProgressValue = p.TotalSteps > 0 ? 100.0 * p.Step / p.TotalSteps : 0;
        });

        try
        {
            var task = _service.CleanAsync(scan, ids, progress, cts.Token);
            _running = task;
            ShowResult(await task);
        }
        catch (InvalidOperationException ex)
        {
            // The scan is too old or not the latest one: nothing was deleted
            ErrorText = ex.Message;
        }
        catch (IOException ex)
        {
            ErrorText = $"Couldn't create the clean log, so nothing was deleted: {ex.Message}";
            Log.Info($"Cleaner: clean log failed | {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            ErrorText = $"Couldn't create the clean log, so nothing was deleted: {ex.Message}";
            Log.Info($"Cleaner: clean log failed | {ex.Message}");
        }
        catch (Exception ex)
        {
            ErrorText = $"Clean failed: {ex.Message}";
            Log.Info($"Cleaner: clean failed | {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            // A scan is used once: whatever happened, the next clean needs a new scan
            ClearScan();
            IsCleaning = false;
            End(cts);
        }
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Cancel()
    {
        StatusText = "Cancelling…";
        _cts?.Cancel();
    }

    private bool HasLog => LogPath is not null;

    /// <summary>Opens the clean log in the default text editor.</summary>
    [RelayCommand(CanExecute = nameof(HasLog))]
    private void OpenLog()
    {
        if (LogPath is not { } path)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't open the log: {ex.Message}";
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts?.Cancel();

        // Let a running clean stop between files and close its log (it stops within one file)
        try
        {
            _running?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Cancelled or failed: either way it has stopped
        }
    }

    private CancellationTokenSource Begin()
    {
        var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        return cts;
    }

    private void End(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_cts, cts))
        {
            _cts = null;
        }

        cts.Dispose();
        _running = null;
        IsBusy = false;
        RefreshFreeSpace();
    }

    private void ShowScan(CleanScanResult scan)
    {
        _scan = scan;
        foreach (var section in scan.Sections.Where(s => s.Scope == CleanScope.User))
        {
            Sections.Add(new CleanSectionViewModel(section, UpdateSelection));
        }

        ScanSummaryText = scan.TotalItems > 0
            ? $"Found {ByteFormatter.Format(scan.TotalBytes)} in {CleanSectionViewModel.Plural(scan.TotalItems, "item")}"
            : "Nothing to clean";
        WarningsText = string.Join(Environment.NewLine, scan.Warnings);
        StatusText = $"Scanned at {scan.ScannedAtUtc.ToLocalTime():t}. Nothing was deleted.";
        HasScan = true;
        UpdateSelection();
    }

    private void ShowResult(CleanRunResult result)
    {
        int items = result.CleanedItems + result.PartlyCleanedItems;
        ResultTitle = $"{(result.Cancelled ? "Cancelled. " : "")}Freed {ByteFormatter.Format(result.FreedBytes)} " +
                      $"across {CleanSectionViewModel.Plural(items, "item")} ({CleanSectionViewModel.Plural(result.DeletedFiles, "file")})";

        if (result.FreeBytesBefore is { } before && result.FreeBytesAfter is { } after)
        {
            long delta = (long)after - (long)before;
            string sign = delta >= 0 ? "+" : "−";
            ResultFreeSpaceText = $"Free space: {ByteFormatter.Format(before)} → {ByteFormatter.Format(after)} " +
                                  $"({sign}{ByteFormatter.Format((ulong)Math.Abs(delta))})";
        }
        else
        {
            ResultFreeSpaceText = "Free space: N/A";
        }

        string skipped = CleanSectionViewModel.SkipText(result.SkipCounts, "Skipped");
        if (result.PartlyCleanedItems > 0)
        {
            string partly = $"{CleanSectionViewModel.Plural(result.PartlyCleanedItems, "item")} only partly cleaned";
            skipped = skipped.Length > 0 ? $"{skipped}. {partly}." : $"{partly}.";
        }

        ResultSkippedText = skipped.Length > 0 ? skipped : "Nothing was skipped.";
        LogPath = result.LogPath;
        StatusText = result.Cancelled ? "Clean cancelled. Scan again to see what's left." : "Clean complete. Scan again to see what's left.";
        HasResult = true;
    }

    private void ClearScan()
    {
        _scan = null;
        Sections.Clear();
        HasScan = false;
        ScanSummaryText = "";
        WarningsText = "";
        SelectedBytes = 0;
        SelectedItems = 0;
    }

    private void UpdateSelection()
    {
        ulong bytes = 0;
        int items = 0;
        foreach (var section in Sections.Where(s => s.IsSelected))
        {
            bytes += section.Section.TotalBytes;
            items += section.Section.ItemCount;
        }

        SelectedBytes = bytes;
        SelectedItems = items;
    }
}
