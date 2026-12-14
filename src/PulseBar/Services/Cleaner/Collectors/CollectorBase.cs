using System.IO;
using PulseBar.Models;

namespace PulseBar.Services.Cleaner.Collectors;

/// <summary>Everything a collector needs for one scan.</summary>
public sealed class CleanContext
{
    public required CleanerPaths Paths { get; init; }

    public required SafetyGuard Guard { get; init; }

    /// <summary>Lowercase names of running processes, taken once per scan.</summary>
    public required IReadOnlySet<string> Running { get; init; }

    /// <summary>Package family names of running Store apps (= their folder names in Packages).</summary>
    public IReadOnlySet<string> RunningPackages { get; init; } = new HashSet<string>();

    /// <summary>"Now" for age rules (fixed per scan; tests set it).</summary>
    public DateTime NowUtc { get; init; } = DateTime.UtcNow;

    public CancellationToken Token { get; init; }

    /// <summary>Optional status line for the progress bar ("Scanning Chrome...").</summary>
    public Action<string>? Status { get; init; }
}

/// <summary>A collector builds one or more sections. Scan only: collectors never delete anything.</summary>
public interface ICleanCollector
{
    string Name { get; }

    IReadOnlyList<CleanSection> Collect(CleanContext context);
}

/// <summary>Options for <see cref="CollectorBase.AddChildren"/>.</summary>
public sealed record CollectOptions
{
    /// <summary>The item and everything inside it must be untouched (write and creation time) this long.</summary>
    public TimeSpan? MinAge { get; init; }

    /// <summary>Prefix for the label shown in the UI, e.g. "Chrome" gives "Chrome: Cache_Data".</summary>
    public string? LabelPrefix { get; init; }

    /// <summary>Only files (folders are ignored).</summary>
    public bool FilesOnly { get; init; }

    /// <summary>Extra name filter for the direct child.</summary>
    public Func<string, bool>? NameFilter { get; init; }

    /// <summary>The file must open with FileShare.None (proves no program has it open).</summary>
    public bool RequireExclusiveOpen { get; init; }

    /// <summary>Owner info copied to each candidate, so the clean re-checks it right before deleting.</summary>
    public IReadOnlyList<string> BlockingProcesses { get; init; } = [];

    public string? OwnerDirName { get; init; }

    public string? ChromiumLockDir { get; init; }

    public string? PackageFamily { get; init; }
}

/// <summary>NexaBar's collect_children / push_candidate_if_cleanable, with SafetyGuard on every item.</summary>
public abstract class CollectorBase : ICleanCollector
{
    public abstract string Name { get; }

    public abstract IReadOnlyList<CleanSection> Collect(CleanContext context);

    /// <summary>
    /// Adds each direct child of <paramref name="root"/> as a candidate. The root itself is never a
    /// candidate; a root that is missing, a link or a placeholder adds nothing.
    /// </summary>
    /// <returns>How many candidates were added.</returns>
    protected static int AddChildren(CleanContext context, CleanSection section, string root, CollectOptions? options = null)
    {
        options ??= new CollectOptions();
        if (!CleanFs.IsPlainDirectory(root))
        {
            if (Directory.Exists(root))
            {
                section.AddSkip(root, SkipReason.Link, "cache folder is a link or placeholder");
            }

            return 0;
        }

        int added = 0;
        foreach (var entry in CleanFs.ListChildren(root))
        {
            context.Token.ThrowIfCancellationRequested();
            if (TryAddCandidate(context, section, entry, root, options))
            {
                added++;
            }
        }

        return added;
    }

    /// <summary>Checks one item with SafetyGuard and the age/lock rules, measures it, and adds it.</summary>
    protected static bool TryAddCandidate(CleanContext context, CleanSection section, FileSystemInfo entry, string root, CollectOptions options)
    {
        if (options.FilesOnly && entry is not FileInfo)
        {
            return false;
        }

        if (options.NameFilter is { } filter && !filter(entry.Name))
        {
            return false;
        }

        // Link and placeholder first: cheap, and the guard is never asked to look at them
        var attributes = entry.Attributes;
        if (CleanFs.IsLink(attributes))
        {
            section.AddSkip(entry.FullName, SkipReason.Link, "junction, symlink or mount point");
            return false;
        }

        if (CleanFs.IsCloudPlaceholder(attributes))
        {
            section.AddSkip(entry.FullName, SkipReason.CloudPlaceholder);
            return false;
        }

        var verdict = context.Guard.Check(entry.FullName);
        if (!verdict.Allowed)
        {
            section.AddSkip(entry.FullName, verdict.Reason, verdict.Detail);
            return false;
        }

        var measurement = CleanFs.Measure(entry, context.Guard, context.Token);

        if (options.MinAge is { } minAge && measurement.NewestUtc > context.NowUtc - minAge)
        {
            section.AddSkip(entry.FullName, SkipReason.TooRecent, $"changed within {Describe(minAge)}");
            return false;
        }

        if (measurement.Bytes == 0)
        {
            return false; // Empty folder or zero-byte files: nothing to free
        }

        // Last, because it opens the file: only for items that passed every other rule
        if (options.RequireExclusiveOpen && !CleanFs.CanOpenExclusively(entry.FullName))
        {
            section.AddSkip(entry.FullName, SkipReason.InUse, "open in another program (or can't verify)");
            return false;
        }

        measurement.AddSkipsTo(section, entry.FullName);
        section.Candidates.Add(new CleanCandidate
        {
            Path = entry.FullName,
            RootPath = root,
            IsDirectory = entry is DirectoryInfo,
            Bytes = measurement.Bytes,
            FileCount = measurement.Files,
            NewestUtc = measurement.NewestUtc,
            MinAge = options.MinAge,
            RequireExclusiveOpen = options.RequireExclusiveOpen,
            BlockingProcesses = options.BlockingProcesses,
            OwnerDirName = options.OwnerDirName,
            ChromiumLockDir = options.ChromiumLockDir,
            PackageFamily = options.PackageFamily,
            Label = options.LabelPrefix is { } prefix ? $"{prefix}: {entry.Name}" : null,
        });
        return true;
    }

    /// <summary>Sub-folders of a parent that are real directories (no links, no placeholders).</summary>
    protected static IEnumerable<DirectoryInfo> PlainSubdirectories(string parent) =>
        CleanFs.ListChildren(parent)
            .OfType<DirectoryInfo>()
            .Where(d => !CleanFs.IsLink(d.Attributes) && !CleanFs.IsCloudPlaceholder(d.Attributes));

    /// <summary>Adds a note for each skip reason with a count, e.g. "Skipped 3 links (not followed)".</summary>
    public static void AddSkipNotes(CleanSection section)
    {
        foreach (var (reason, count) in section.SkipCounts.OrderBy(kv => kv.Key))
        {
            string? text = reason switch
            {
                SkipReason.Link => $"Skipped {count} link(s) (not followed)",
                SkipReason.CloudPlaceholder => $"Skipped {count} cloud placeholder(s)",
                SkipReason.InUse => $"Skipped {count} in-use file(s)",
                SkipReason.TooRecent => $"Skipped {count} recently changed item(s)",
                SkipReason.Protected => $"Kept {count} protected item(s)",
                SkipReason.UnsafePath => $"Skipped {count} item(s) with unsafe paths",
                SkipReason.TooDeep => $"Skipped {count} folder(s) nested too deep",
                _ => null, // NotAllowlisted / Inaccessible: logged, not shown
            };

            if (text is not null)
            {
                section.Notes.Add(text);
            }
        }
    }

    protected static string Describe(TimeSpan span) =>
        span.TotalDays >= 1 && span.TotalDays % 1 == 0 ? $"{span.TotalDays:0} day(s)" : $"{span.TotalHours:0} h";
}
