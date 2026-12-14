using System.IO;
using PulseBar.Models;

namespace PulseBar.Services.Cleaner.Collectors;

/// <summary>
/// User-level Windows caches: %TEMP%, crash dumps and error reports, INetCache, GPU shader caches
/// and partial downloads. Scan only.
/// </summary>
public sealed class UserCollector : CollectorBase
{
    public override string Name => "Windows caches";

    public override IReadOnlyList<CleanSection> Collect(CleanContext context)
    {
        var paths = context.Paths;
        var sections = new List<CleanSection>();

        // %TEMP%: only entries untouched for 24h, including everything inside a folder
        context.Status?.Invoke("Scanning temporary files");
        var temp = new CleanSection { Id = "temp", Title = "Temporary files" };
        if (context.Guard.IsUsableRoot(paths.Temp, out string? problem))
        {
            AddChildren(context, temp, paths.Temp, new CollectOptions { MinAge = CleanTargets.TempMinAge });
        }
        else
        {
            temp.Notes.Add($"Skipped %TEMP%: {problem}");
        }

        sections.Add(temp);

        context.Status?.Invoke("Scanning crash dumps and error reports");
        var crash = new CleanSection { Id = "crash", Title = "Crash dumps & error reports" };
        foreach (var (label, root) in CleanTargets.UserCacheRoots(paths))
        {
            AddChildren(context, crash, root, new CollectOptions { LabelPrefix = label });
        }

        sections.Add(crash);

        // INetCache; Content.Outlook (opened Outlook attachments) is protected by the denylist
        context.Status?.Invoke("Scanning Internet cache");
        var inet = new CleanSection { Id = "inetcache", Title = "Internet cache (Windows)" };
        AddChildren(context, inet, CleanTargets.InternetCache(paths));
        sections.Add(inet);

        context.Status?.Invoke("Scanning GPU shader caches");
        sections.Add(CollectGpuCaches(context));

        context.Status?.Invoke("Scanning partial downloads");
        sections.Add(CollectPartialDownloads(context));

        foreach (var section in sections)
        {
            AddSkipNotes(section);
        }

        return sections;
    }

    /// <summary>A GPU cache is cleaned only if nothing in it changed in the last 24h (a game may be using it).</summary>
    private static CleanSection CollectGpuCaches(CleanContext context)
    {
        var section = new CleanSection { Id = "gpu", Title = "GPU shader caches" };
        var recentlyUsed = new List<string>();

        foreach (var (label, root) in CleanTargets.GpuCaches(context.Paths))
        {
            context.Token.ThrowIfCancellationRequested();
            if (!Directory.Exists(root))
            {
                continue;
            }

            // Collect into a scratch section first, then keep it only if the whole cache is quiet
            var scratch = new CleanSection { Id = section.Id, Title = section.Title };
            AddChildren(context, scratch, root, new CollectOptions { LabelPrefix = label });

            DateTime quietSince = context.NowUtc - CleanTargets.GpuQuietPeriod;
            bool recent = scratch.Candidates.Any(c => c.NewestUtc > quietSince) ||
                          scratch.SkipCount(SkipReason.InUse) > 0 ||
                          IsNewerThan(root, quietSince);
            if (recent)
            {
                recentlyUsed.Add(label);
                continue;
            }

            section.Candidates.AddRange(scratch.Candidates);
            foreach (var skip in scratch.Skipped)
            {
                section.AddSkip(skip.Path, skip.Reason, skip.Detail);
            }
        }

        if (recentlyUsed.Count > 0)
        {
            section.Notes.Add($"Skipped (used in the last 24 h): {string.Join(", ", recentlyUsed)}");
        }

        return section;
    }

    private static bool IsNewerThan(string directory, DateTime cutoffUtc)
    {
        try
        {
            return CleanFs.NewestTimeUtc(new DirectoryInfo(directory)) > cutoffUtc;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// *.crdownload, *.part, *.partial directly in Downloads, older than 1 day, and only if the file
    /// opens with FileShare.None (no program has it open). If that can't be verified, it is skipped.
    /// </summary>
    private static CleanSection CollectPartialDownloads(CleanContext context)
    {
        var section = new CleanSection { Id = "downloads", Title = "Partial downloads" };
        if (context.Paths.Downloads is not { } downloads || !Directory.Exists(downloads))
        {
            return section;
        }

        AddChildren(context, section, downloads, new CollectOptions
        {
            FilesOnly = true,
            NameFilter = CleanTargets.IsPartialDownloadName,
            MinAge = CleanTargets.PartialDownloadMinAge,
            RequireExclusiveOpen = true,
        });
        return section;
    }
}
