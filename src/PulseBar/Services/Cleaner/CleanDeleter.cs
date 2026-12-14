using System.IO;
using PulseBar.Models;

namespace PulseBar.Services.Cleaner;

/// <summary>What one clean did. Partial if cancelled.</summary>
public sealed class CleanRunResult
{
    private readonly Dictionary<SkipReason, int> _skipCounts = [];

    public ulong FreedBytes { get; internal set; }

    /// <summary>Candidates that are completely gone.</summary>
    public int CleanedItems { get; internal set; }

    /// <summary>Candidates where some files were deleted and some were kept (in use, links...).</summary>
    public int PartlyCleanedItems { get; internal set; }

    public int DeletedFiles { get; internal set; }

    public ulong? FreeBytesBefore { get; internal set; }

    public ulong? FreeBytesAfter { get; internal set; }

    public string? LogPath { get; internal set; }

    public bool Cancelled { get; internal set; }

    /// <summary>Skips by reason. InUse counts files; the others count items or entries.</summary>
    public IReadOnlyDictionary<SkipReason, int> SkipCounts => _skipCounts;

    public int SkipCount(SkipReason reason) => _skipCounts.GetValueOrDefault(reason);

    internal void AddSkip(SkipReason reason) => _skipCounts[reason] = _skipCounts.GetValueOrDefault(reason) + 1;
}

/// <summary>
/// Deletes scan candidates. Every candidate is re-validated right before it is touched: owner app
/// not running, SafetyGuard.Check, age rule, exclusive open. The recursive delete is our own and
/// never follows a junction, symlink or mount point: each entry's attributes are checked before
/// it is entered or deleted, and a link is skipped (left as is, its target untouched).
/// A locked or denied file is skipped and counted as in use; nothing stops the run but Cancel.
/// No ACL change, no ownership change, no process is killed; only ReadOnly is cleared, on files.
/// </summary>
public sealed class CleanDeleter
{
    private readonly SafetyGuard _guard;
    private readonly ICleanRecorder _log;
    private readonly IReadOnlySet<string> _running;
    private readonly IReadOnlySet<string> _runningPackages;
    private readonly DateTime _nowUtc;
    private readonly CancellationToken _token;
    private readonly CleanRunResult _result;

    public CleanDeleter(SafetyGuard guard, ICleanRecorder log, IReadOnlySet<string> running,
        IReadOnlySet<string> runningPackages, DateTime nowUtc, CleanRunResult result, CancellationToken token)
    {
        _guard = guard;
        _log = log;
        _running = running;
        _runningPackages = runningPackages;
        _nowUtc = nowUtc;
        _result = result;
        _token = token;
    }

    /// <summary>Deletes one candidate (whatever is safe of it) and records the outcome.</summary>
    public void Delete(CleanCandidate candidate)
    {
        if (OwnerRunning(candidate) is { } owner)
        {
            Skip(candidate.Path, SkipReason.AppRunning, $"{owner} is running");
            return;
        }

        var verdict = _guard.Check(candidate.Path);
        if (!verdict.Allowed)
        {
            Skip(candidate.Path, verdict.Reason, verdict.Detail);
            return;
        }

        // Still the same kind of item as at scan time (the guard already rejected links)
        bool stillThere = candidate.IsDirectory ? Directory.Exists(candidate.Path) : File.Exists(candidate.Path);
        if (!stillThere)
        {
            Skip(candidate.Path, SkipReason.Inaccessible, "gone or changed since the scan");
            return;
        }

        FileSystemInfo item = candidate.IsDirectory ? new DirectoryInfo(candidate.Path) : new FileInfo(candidate.Path);

        if (candidate.MinAge is { } minAge &&
            CleanFs.Measure(item, _guard, _token).NewestUtc > _nowUtc - minAge)
        {
            Skip(candidate.Path, SkipReason.TooRecent, "changed since the scan");
            return;
        }

        if (candidate.RequireExclusiveOpen && !CleanFs.CanOpenExclusively(candidate.Path))
        {
            Skip(candidate.Path, SkipReason.InUse, "open in another program (or can't verify)");
            return;
        }

        int skipsBefore = TotalSkips();
        int filesBefore = _result.DeletedFiles;

        if (item is FileInfo file)
        {
            DeleteFile(file);
        }
        else
        {
            DeleteTree(candidate.Path, candidate.Path, depth: 0);
            TryRemoveEmptyDirectory(candidate.Path);
        }

        bool gone = !File.Exists(candidate.Path) && !Directory.Exists(candidate.Path);
        if (gone)
        {
            _result.CleanedItems++;
        }
        else if (_result.DeletedFiles > filesBefore || TotalSkips() > skipsBefore)
        {
            _result.PartlyCleanedItems++;
        }
    }

    /// <summary>The owner that is running now, or null. Checked fresh for every candidate.</summary>
    private string? OwnerRunning(CleanCandidate candidate)
    {
        if (candidate.BlockingProcesses.FirstOrDefault(_running.Contains) is { } process)
        {
            return process;
        }

        if (candidate.OwnerDirName is { } dirName && RunningApps.DirBelongsToRunningApp(dirName, _running))
        {
            return dirName;
        }

        if (candidate.ChromiumLockDir is { } lockDir && RunningApps.HasChromiumLock(lockDir))
        {
            return Path.GetFileName(lockDir);
        }

        if (candidate.PackageFamily is { } family && _runningPackages.Contains(family))
        {
            return family.Split('_')[0];
        }

        return null;
    }

    /// <summary>Our own recursive delete: checks every entry before entering or deleting it.</summary>
    private void DeleteTree(string candidateRoot, string directory, int depth)
    {
        foreach (var entry in CleanFs.ListChildren(directory))
        {
            _token.ThrowIfCancellationRequested();
            string path = entry.FullName;
            var attributes = entry.Attributes;

            if (!SafetyGuard.IsStrictlyInside(path, candidateRoot))
            {
                Skip(path, SkipReason.UnsafePath, "outside the scanned item");
                continue;
            }

            if (CleanFs.IsLink(attributes))
            {
                Skip(path, SkipReason.Link, "link left as is; its target is not touched");
                continue;
            }

            if (CleanFs.IsCloudPlaceholder(attributes))
            {
                Skip(path, SkipReason.CloudPlaceholder, null);
                continue;
            }

            if (_guard.IsProtected(path))
            {
                Skip(path, SkipReason.Protected, null);
                continue;
            }

            if (entry is FileInfo file)
            {
                DeleteFile(file);
                continue;
            }

            if (depth + 1 >= CleanFs.MaxDepth)
            {
                Skip(path, SkipReason.TooDeep, $"deeper than {CleanFs.MaxDepth} levels");
                continue;
            }

            // Fresh look right before entering: if it became a link since the listing, don't follow it
            if (!IsPlainDirectoryNow(path))
            {
                Skip(path, SkipReason.Link, "changed into a link; not followed");
                continue;
            }

            DeleteTree(candidateRoot, path, depth + 1);
            TryRemoveEmptyDirectory(path);
        }
    }

    private void DeleteFile(FileInfo file)
    {
        string path = file.FullName;
        ulong bytes;
        FileAttributes attributes;
        try
        {
            // Fresh attributes: never delete through something that became a link or placeholder
            attributes = File.GetAttributes(path);
            if (CleanFs.IsLink(attributes) || CleanFs.IsCloudPlaceholder(attributes) || (attributes & FileAttributes.Directory) != 0)
            {
                Skip(path, SkipReason.Link, "changed since the listing");
                return;
            }

            file.Refresh();
            bytes = (ulong)Math.Max(0, file.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Skip(path, SkipReason.Inaccessible, ex.GetType().Name);
            return;
        }

        bool clearedReadOnly = false;
        try
        {
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                // The only attribute change allowed, and only on files inside an allowlisted cache root
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                clearedReadOnly = true;
            }

            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (clearedReadOnly)
            {
                try
                {
                    File.SetAttributes(path, attributes);
                }
                catch
                {
                    // Best effort
                }
            }

            Skip(path, SkipReason.InUse, ex.GetType().Name);
            return;
        }

        // Recorded outside the try: a failing recorder (e.g. a broken pipe) must stop the run,
        // not be counted as a file in use
        _result.FreedBytes += bytes;
        _result.DeletedFiles++;
        _log.Deleted(path, bytes);
    }

    /// <summary>Removes a directory only if it is now empty and still a real directory (not a link).</summary>
    private void TryRemoveEmptyDirectory(string path)
    {
        if (!IsPlainDirectoryNow(path))
        {
            return;
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path, recursive: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept: not empty any more, in use, or read-only folder
        }
    }

    private static bool IsPlainDirectoryNow(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.Directory) != 0 &&
                   !CleanFs.IsLink(attributes) && !CleanFs.IsCloudPlaceholder(attributes);
        }
        catch
        {
            return false;
        }
    }

    private void Skip(string path, SkipReason reason, string? detail)
    {
        _result.AddSkip(reason);
        _log.Skipped(path, reason, detail);
    }

    private int TotalSkips() => _result.SkipCounts.Values.Sum();
}
