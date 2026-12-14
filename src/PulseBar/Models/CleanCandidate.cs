namespace PulseBar.Models;

/// <summary>
/// One item a clean would remove: a file or folder directly inside an allowlisted cache root
/// (the same idea as NexaBar's CleanCandidate). A Clean deletes only candidates found by a scan,
/// and re-checks each one with SafetyGuard right before deleting it.
/// </summary>
public sealed class CleanCandidate
{
    /// <summary>Full, normalized path of the file or folder.</summary>
    public required string Path { get; init; }

    /// <summary>The cache root the item was found directly inside (e.g. ...\Default\Cache).</summary>
    public required string RootPath { get; init; }

    public bool IsDirectory { get; init; }

    /// <summary>Size measured at scan time, without following links.</summary>
    public ulong Bytes { get; init; }

    /// <summary>Files counted at scan time (1 for a single file).</summary>
    public int FileCount { get; init; }

    /// <summary>Newest write or creation time of the item and everything inside it, at scan time.</summary>
    public DateTime NewestUtc { get; init; }

    /// <summary>
    /// Age rule the item passed at scan time (null = none). Re-checked before delete: if anything
    /// inside was written since, the item is skipped.
    /// </summary>
    public TimeSpan? MinAge { get; init; }

    /// <summary>The file must open with FileShare.None right before delete (partial downloads).</summary>
    public bool RequireExclusiveOpen { get; init; }

    /// <summary>Exact process names that block this item; re-checked right before delete.</summary>
    public IReadOnlyList<string> BlockingProcesses { get; init; } = [];

    /// <summary>Electron app folder name, re-checked against running processes right before delete.</summary>
    public string? OwnerDirName { get; init; }

    /// <summary>Chromium user-data folder whose "lockfile" means the owner is running; re-checked before delete.</summary>
    public string? ChromiumLockDir { get; init; }

    /// <summary>Store package family; re-checked against running packages right before delete.</summary>
    public string? PackageFamily { get; init; }

    /// <summary>Shown in the UI instead of the file name when set.</summary>
    public string? Label { get; init; }

    public string DisplayName => Label ?? System.IO.Path.GetFileName(Path);
}
