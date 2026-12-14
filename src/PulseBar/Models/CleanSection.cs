namespace PulseBar.Models;

/// <summary>Which process may clean a section: the normal app, or the elevated --clean-system process.</summary>
public enum CleanScope
{
    User,
    System,
}

/// <summary>Why an item was left alone. Shown as notes, and written to the clean log.</summary>
public enum SkipReason
{
    /// <summary>Not strictly inside an allowlisted cache root.</summary>
    NotAllowlisted,

    /// <summary>Matches the denylist.</summary>
    Protected,

    /// <summary>A junction, symlink or mount point, or a path that goes through one.</summary>
    Link,

    /// <summary>A cloud (OneDrive) placeholder: never opened, so it is never downloaded.</summary>
    CloudPlaceholder,

    /// <summary>Open in another program.</summary>
    InUse,

    /// <summary>Written more recently than the section's age rule allows.</summary>
    TooRecent,

    /// <summary>The path failed normalization (.., \\?\, UNC, alternate data stream, 8.3 name...).</summary>
    UnsafePath,

    /// <summary>Could not be read, or no longer exists.</summary>
    Inaccessible,

    /// <summary>Deeper than the measuring limit.</summary>
    TooDeep,

    /// <summary>The app that owns it was running when the clean started.</summary>
    AppRunning,
}

/// <summary>One item that was not added (or not deleted), with the reason.</summary>
public sealed record CleanSkip(string Path, SkipReason Reason, string? Detail = null);

/// <summary>
/// A group of candidates shown as one checkbox in the Clean tab (NexaBar's CleanSection).
/// </summary>
/// <summary>What Windows reports for the current user's Recycle Bin on all drives.</summary>
public sealed record RecycleBinInfo(ulong Bytes, long Items);

public sealed class CleanSection
{
    /// <summary>Most skip records kept per section; counts are always exact.</summary>
    public const int MaxSkipRecords = 500;

    private readonly Dictionary<SkipReason, int> _skipCounts = [];

    public required string Id { get; init; }

    public required string Title { get; init; }

    public CleanScope Scope { get; init; } = CleanScope.User;

    /// <summary>Optional sections (Recycle Bin, browser AI model, MEMORY.DMP) start unchecked.</summary>
    public bool IsOptional { get; init; }

    public bool SelectedByDefault => !IsOptional;

    /// <summary>E.g. "Skipped running: Chrome". Shown under the section title.</summary>
    public List<string> Notes { get; } = [];

    public List<CleanCandidate> Candidates { get; } = [];

    /// <summary>The first <see cref="MaxSkipRecords"/> skips, for the clean log.</summary>
    public List<CleanSkip> Skipped { get; } = [];

    public IReadOnlyDictionary<SkipReason, int> SkipCounts => _skipCounts;

    /// <summary>
    /// Set only for the Recycle Bin section, which has no file candidates: it is emptied as a whole
    /// through the shell, and only if it hasn't grown since this scan.
    /// </summary>
    public RecycleBinInfo? RecycleBin { get; init; }

    public ulong TotalBytes
    {
        get
        {
            if (RecycleBin is { } bin)
            {
                return bin.Bytes;
            }

            ulong total = 0;
            foreach (var candidate in Candidates)
            {
                total += candidate.Bytes;
            }

            return total;
        }
    }

    public int ItemCount => RecycleBin is { } bin ? (int)Math.Min(bin.Items, int.MaxValue) : Candidates.Count;

    public void AddSkip(string path, SkipReason reason, string? detail = null)
    {
        _skipCounts[reason] = _skipCounts.GetValueOrDefault(reason) + 1;
        if (Skipped.Count < MaxSkipRecords)
        {
            Skipped.Add(new CleanSkip(path, reason, detail));
        }
    }

    /// <summary>The count for one reason (0 if none).</summary>
    public int SkipCount(SkipReason reason) => _skipCounts.GetValueOrDefault(reason);
}
