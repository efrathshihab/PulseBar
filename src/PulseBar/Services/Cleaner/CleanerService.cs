using System.IO;
using PulseBar.Models;
using PulseBar.Services.Cleaner.Collectors;
using PulseBar.Utilities;

namespace PulseBar.Services.Cleaner;

/// <summary>Progress of a scan: which step is running, out of how many.</summary>
public sealed record CleanProgress(string Status, int Step, int TotalSteps);

/// <summary>What a scan (dry run) found. Nothing has been deleted.</summary>
public sealed class CleanScanResult
{
    public required IReadOnlyList<CleanSection> Sections { get; init; }

    /// <summary>Free space on the system drive before anything ran; null = N/A.</summary>
    public ulong? FreeBytesBefore { get; init; }

    public DateTime ScannedAtUtc { get; init; }

    /// <summary>Problems that disabled a whole target (e.g. %TEMP% points to an unsafe folder).</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public ulong TotalBytes => Sections.Aggregate(0UL, (sum, s) => sum + s.TotalBytes);

    public int TotalItems => Sections.Sum(s => s.ItemCount);
}

/// <summary>
/// Scan (dry run) and Clean. A clean deletes only what the latest scan found, in the sections the
/// user picked, and re-validates every item right before deleting it (see CleanDeleter).
/// Work runs on its own background thread at below-normal priority, so the UI never waits and
/// the rest of the PC barely notices; it can be cancelled, and reports progress.
/// </summary>
public sealed class CleanerService
{
    private readonly CleanerPaths _paths;
    private readonly Func<IReadOnlySet<string>> _runningSnapshot;
    private readonly Func<IReadOnlySet<string>> _runningPackagesSnapshot;
    private readonly Func<DateTime> _utcNow;
    private readonly Action<string> _log;
    private readonly IRecycleBin? _recycleBin;

    public const string RecycleBinSectionId = "recycle-bin";
    private readonly string _auditLogDirectory;
    private readonly Lock _gate = new();
    private CleanScanResult? _latestScan;
    private bool _busy;

    /// <summary>A scan older than this must be repeated before cleaning.</summary>
    public static readonly TimeSpan MaxScanAge = TimeSpan.FromMinutes(30);

    /// <param name="paths">Folders to work in (tests pass a sandbox).</param>
    /// <param name="runningSnapshot">Running process names (tests pass a fixed set).</param>
    /// <param name="utcNow">Clock for age rules (tests pass a fixed time).</param>
    /// <param name="log">Where summary lines go (default: PulseBar's log; tests pass a no-op).</param>
    /// <param name="runningPackagesSnapshot">Package families of running Store apps (tests pass a fixed set).</param>
    /// <param name="auditLogDirectory">Where clean-*.log goes (default: %LOCALAPPDATA%\PulseBar\logs of these paths).</param>
    /// <param name="recycleBin">
    /// The Recycle Bin, or null for no Recycle Bin section (the default, so tests never touch the real one).
    /// </param>
    public CleanerService(CleanerPaths paths, Func<IReadOnlySet<string>>? runningSnapshot = null,
        Func<DateTime>? utcNow = null, Action<string>? log = null, Func<IReadOnlySet<string>>? runningPackagesSnapshot = null,
        string? auditLogDirectory = null, IRecycleBin? recycleBin = null)
    {
        _recycleBin = recycleBin;
        _auditLogDirectory = auditLogDirectory ?? Path.Combine(paths.PulseBarData, "logs");
        _paths = paths;
        _runningSnapshot = runningSnapshot ?? RunningApps.Snapshot;
        _runningPackagesSnapshot = runningPackagesSnapshot ?? RunningApps.PackageFamilySnapshot;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _log = log ?? Log.Info;
    }

    /// <summary>The service for the current user, or null if their folders can't be resolved (shown as N/A).</summary>
    public static CleanerService? CreateForCurrentUser()
    {
        try
        {
            return new CleanerService(CleanerPaths.FromEnvironment(), recycleBin: new ShellRecycleBin());
        }
        catch (Exception ex)
        {
            Log.Error("Cleaner: could not resolve user folders", ex);
            return null;
        }
    }

    public CleanerPaths Paths => _paths;

    /// <summary>User-level collectors, in the order their sections are shown.</summary>
    public static IReadOnlyList<ICleanCollector> UserCollectors() =>
        [new UserCollector(), new BrowserCollector(), new AppCacheCollector(), new DevCollector()];

    /// <summary>The scan a clean may use, or null (none yet, or already used by a clean).</summary>
    public CleanScanResult? LatestScan
    {
        get
        {
            lock (_gate)
            {
                return _latestScan;
            }
        }
    }

    /// <summary>Scans every user-level target and returns what a clean would free. Deletes nothing.</summary>
    public Task<CleanScanResult> ScanAsync(IProgress<CleanProgress>? progress = null, CancellationToken token = default)
    {
        Enter();
        return RunBelowNormal(() =>
        {
            try
            {
                var result = Scan(CleanScope.User, UserCollectors(), progress, token);
                lock (_gate)
                {
                    _latestScan = result;
                }

                return result;
            }
            finally
            {
                Leave();
            }
        }, token, onStartFailed: Leave);
    }

    /// <summary>
    /// Deletes the candidates of the chosen sections of <paramref name="scan"/>, which must be the
    /// latest scan and younger than <see cref="MaxScanAge"/>. User-level sections only (system
    /// sections need the elevated process). Afterwards a new scan is needed. Cancelling stops
    /// between files and returns what was done so far.
    /// </summary>
    /// <exception cref="InvalidOperationException">Not the latest scan, too old, or another scan/clean is running.</exception>
    /// <exception cref="IOException">The audit log can't be created (nothing is deleted without it).</exception>
    public Task<CleanRunResult> CleanAsync(CleanScanResult scan, IReadOnlyCollection<string> sectionIds,
        IProgress<CleanProgress>? progress = null, CancellationToken token = default)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(scan, _latestScan))
            {
                throw new InvalidOperationException("Only the latest scan can be cleaned. Scan again.");
            }

            if (_utcNow() - scan.ScannedAtUtc > MaxScanAge)
            {
                throw new InvalidOperationException("The scan is too old. Scan again.");
            }
        }

        Enter();
        return RunBelowNormal(() =>
        {
            try
            {
                return Clean(scan, sectionIds, progress, token);
            }
            finally
            {
                lock (_gate)
                {
                    // A scan is used once: the next clean needs a fresh one
                    if (ReferenceEquals(_latestScan, scan))
                    {
                        _latestScan = null;
                    }
                }

                Leave();
            }
        }, token, onStartFailed: Leave);
    }

    private void Enter()
    {
        lock (_gate)
        {
            if (_busy)
            {
                throw new InvalidOperationException("A scan or clean is already running.");
            }

            _busy = true;
        }
    }

    private void Leave()
    {
        lock (_gate)
        {
            _busy = false;
        }
    }

    private CleanRunResult Clean(CleanScanResult scan, IReadOnlyCollection<string> sectionIds, IProgress<CleanProgress>? progress, CancellationToken token)
    {
        var selected = new HashSet<string>(sectionIds, StringComparer.Ordinal);
        var sections = scan.Sections.Where(s => selected.Contains(s.Id) && s.Scope == CleanScope.User).ToList();
        var candidates = sections.SelectMany(s => s.Candidates).ToList();

        var result = new CleanRunResult { FreeBytesBefore = GetSystemDriveFreeBytes() };
        DateTime nowUtc = _utcNow();

        using var log = CleanAuditLog.Create(_auditLogDirectory, nowUtc.ToLocalTime());
        result.LogPath = log.FilePath;
        log.Line($"PulseBar clean started. Scan from {scan.ScannedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}.");
        log.Line($"Sections: {string.Join(", ", sections.Select(s => $"{s.Title} ({s.ItemCount} items, {s.TotalBytes} bytes)"))}");
        log.Line($"Free space before: {result.FreeBytesBefore?.ToString() ?? "N/A"} bytes");

        // Fresh "who is running" for the re-check right before each delete
        var guard = new SafetyGuard(_paths, CleanScope.User);
        var deleter = new CleanDeleter(guard, log, _runningSnapshot(), _runningPackagesSnapshot(), nowUtc, result, token);

        for (int i = 0; i < candidates.Count; i++)
        {
            if (token.IsCancellationRequested)
            {
                result.Cancelled = true;
                break;
            }

            var candidate = candidates[i];
            progress?.Report(new CleanProgress($"Cleaning {candidate.DisplayName}", i, candidates.Count));
            try
            {
                deleter.Delete(candidate);
            }
            catch (OperationCanceledException)
            {
                result.Cancelled = true;
                break;
            }
            catch (Exception ex)
            {
                // One bad item never stops the run
                result.AddSkip(SkipReason.Inaccessible);
                log.Skipped(candidate.Path, SkipReason.Inaccessible, $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        // The Recycle Bin goes last, as a whole, and only if nothing was cancelled
        if (sections.FirstOrDefault(s => s.RecycleBin is not null) is { RecycleBin: { } seen } && _recycleBin is not null)
        {
            if (result.Cancelled || token.IsCancellationRequested)
            {
                result.Cancelled = true;
            }
            else
            {
                progress?.Report(new CleanProgress("Emptying the Recycle Bin", candidates.Count, candidates.Count));
                EmptyRecycleBin(_recycleBin, seen, log, result);
            }
        }

        result.FreeBytesAfter = GetSystemDriveFreeBytes();
        string skips = string.Join(", ", result.SkipCounts.Select(kv => $"{kv.Key} {kv.Value}"));
        log.Line($"{(result.Cancelled ? "Cancelled" : "Finished")}: freed {result.FreedBytes} bytes, {result.DeletedFiles} files; " +
                 $"{result.CleanedItems} items removed, {result.PartlyCleanedItems} partly; skipped: {(skips.Length > 0 ? skips : "none")}");
        log.Line($"Free space after: {result.FreeBytesAfter?.ToString() ?? "N/A"} bytes");
        progress?.Report(new CleanProgress(result.Cancelled ? "Clean cancelled" : "Clean complete", candidates.Count, candidates.Count));

        _log($"Cleaner: {(result.Cancelled ? "cancelled" : "finished")}, freed {ByteFormatter.Format(result.FreedBytes)} " +
             $"in {result.DeletedFiles} files; log {log.FilePath}");
        return result;
    }

    private static CleanSection ScanRecycleBin(IRecycleBin bin)
    {
        var info = bin.Query();
        var section = new CleanSection
        {
            Id = RecycleBinSectionId,
            Title = "Recycle Bin",
            IsOptional = true,
            RecycleBin = info ?? new RecycleBinInfo(0, 0),
        };

        if (info is null)
        {
            section.Notes.Add("N/A: Windows couldn't report the Recycle Bin size");
        }
        else if (info.Items > 0 || info.Bytes > 0)
        {
            section.Notes.Add("Emptied as a whole on all drives; deleted files can't be restored afterwards.");
            section.Notes.Add("Skipped if anything is added to the Recycle Bin after the scan.");
        }

        return section;
    }

    /// <summary>
    /// Empties the Recycle Bin through the shell, but only if it holds no more than the scan showed:
    /// anything deleted since then hasn't been seen by the user, so the whole bin is kept.
    /// </summary>
    private static void EmptyRecycleBin(IRecycleBin bin, RecycleBinInfo seen, CleanAuditLog log, CleanRunResult result)
    {
        const string label = "Recycle Bin";
        var now = bin.Query();
        if (now is null)
        {
            result.AddSkip(SkipReason.Inaccessible);
            log.Skipped(label, SkipReason.Inaccessible, "size unavailable");
            return;
        }

        if (now.Items == 0 && now.Bytes == 0)
        {
            log.Line("Recycle Bin: already empty");
            return;
        }

        if (now.Items > seen.Items || now.Bytes > seen.Bytes)
        {
            result.AddSkip(SkipReason.TooRecent);
            log.Skipped(label, SkipReason.TooRecent, $"changed since the scan ({now.Items} items, {now.Bytes} bytes now)");
            return;
        }

        if (bin.Empty() is { } error)
        {
            result.AddSkip(SkipReason.Inaccessible);
            log.Skipped(label, SkipReason.Inaccessible, error);
            return;
        }

        result.FreedBytes += now.Bytes;
        result.CleanedItems += (int)Math.Min(now.Items, int.MaxValue);
        log.Line($"EMPTIED\t{now.Bytes}\tRecycle Bin ({now.Items} items)");
    }

    /// <summary>Scans the system targets (used by the elevated process in Phase 3). Deletes nothing.</summary>
    public Task<CleanScanResult> ScanSystemAsync(IProgress<CleanProgress>? progress = null, CancellationToken token = default) =>
        RunBelowNormal(() => Scan(CleanScope.System, [new SystemCollector()], progress, token), token);

    /// <summary>Free bytes on the Windows drive, or null (N/A).</summary>
    public static ulong? GetSystemDriveFreeBytes()
    {
        try
        {
            string? root = Path.GetPathRoot(Environment.SystemDirectory);
            return root is null ? null : (ulong)new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    private CleanScanResult Scan(CleanScope scope, IReadOnlyList<ICleanCollector> collectors, IProgress<CleanProgress>? progress, CancellationToken token)
    {
        ulong? freeBefore = GetSystemDriveFreeBytes();
        var guard = new SafetyGuard(_paths, scope);
        int step = 0;
        int total = collectors.Count;

        var context = new CleanContext
        {
            Paths = _paths,
            Guard = guard,
            Running = _runningSnapshot(),
            RunningPackages = scope == CleanScope.User ? _runningPackagesSnapshot() : new HashSet<string>(),
            NowUtc = _utcNow(),
            Token = token,
            Status = status => progress?.Report(new CleanProgress(status, step, total)),
        };

        var sections = new List<CleanSection>();
        foreach (var collector in collectors)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report(new CleanProgress($"Scanning {collector.Name.ToLowerInvariant()}", step, total));
            try
            {
                sections.AddRange(collector.Collect(context));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One collector failing never stops the others
                _log($"Cleaner: {collector.Name} scan failed | {ex.GetType().Name}: {ex.Message}");
                var failed = new CleanSection { Id = $"error-{collector.Name}", Title = collector.Name, Scope = scope };
                failed.Notes.Add("N/A: could not scan (see log)");
                sections.Add(failed);
            }

            step++;
        }

        if (scope == CleanScope.User && _recycleBin is not null)
        {
            token.ThrowIfCancellationRequested();
            sections.Add(ScanRecycleBin(_recycleBin));
        }

        RemoveOverlaps(sections);
        foreach (var section in sections)
        {
            section.Candidates.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        }

        progress?.Report(new CleanProgress("Scan complete", total, total));

        var result = new CleanScanResult
        {
            Sections = sections,
            FreeBytesBefore = freeBefore,
            ScannedAtUtc = context.NowUtc,
            Warnings = guard.Warnings,
        };
        _log($"Cleaner: {scope} scan found {result.TotalItems} items, {ByteFormatter.Format(result.TotalBytes)} (dry run, nothing deleted)");
        return result;
    }

    /// <summary>
    /// Lists each item once: an exact duplicate keeps its first section, and an item inside another
    /// candidate is dropped (the outer one already covers it). Hash lookups of each item's parent folders.
    /// </summary>
    private static void RemoveOverlaps(List<CleanSection> sections)
    {
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in sections.SelectMany(s => s.Candidates))
        {
            all.Add(candidate.Path);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in sections)
        {
            section.Candidates.RemoveAll(candidate =>
            {
                if (!seen.Add(candidate.Path))
                {
                    return true;
                }

                for (string? dir = Path.GetDirectoryName(candidate.Path); dir is not null; dir = Path.GetDirectoryName(dir))
                {
                    if (all.Contains(dir))
                    {
                        return true;
                    }
                }

                return false;
            });
        }
    }

    /// <summary>Runs work on a dedicated below-normal-priority background thread.</summary>
    private Task<T> RunBelowNormal<T>(Func<T> work, CancellationToken token, Action? onStartFailed = null)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(work());
            }
            catch (OperationCanceledException)
            {
                completion.SetCanceled(token);
            }
            catch (Exception ex)
            {
                _log($"Cleaner: background work failed | {ex.GetType().Name}: {ex.Message}");
                completion.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "PulseBar cleaner",
        };

        try
        {
            thread.Start();
        }
        catch
        {
            onStartFailed?.Invoke();
            throw;
        }

        return completion.Task;
    }
}
