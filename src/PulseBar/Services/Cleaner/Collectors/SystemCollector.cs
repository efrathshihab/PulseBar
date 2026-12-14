using System.IO;
using PulseBar.Models;

namespace PulseBar.Services.Cleaner.Collectors;

/// <summary>
/// System-level targets, for the elevated --clean-system process only (Phase 3). All targets are
/// hardcoded here; nothing comes from arguments. Every item must be older than 7 days. It never
/// looks inside any user profile (the guard's system scope protects the whole Users folder).
/// Scan only.
/// </summary>
public sealed class SystemCollector : CollectorBase
{
    public override string Name => "System files";

    public override IReadOnlyList<CleanSection> Collect(CleanContext context)
    {
        if (context.Guard.Scope != CleanScope.System)
        {
            throw new InvalidOperationException("SystemCollector needs a system-scope SafetyGuard.");
        }

        var paths = context.Paths;
        var age = new CollectOptions { MinAge = CleanTargets.SystemMinAge };

        context.Status?.Invoke("Scanning Windows temp and error reports");
        var temp = new CleanSection { Id = "system-temp", Title = "Windows temp & error reports", Scope = CleanScope.System };
        AddChildren(context, temp, CleanTargets.SystemTemp(paths), age with { LabelPrefix = "Windows Temp" });
        foreach (string root in CleanTargets.SystemErrorReports(paths))
        {
            AddChildren(context, temp, root, age with { LabelPrefix = "System error reports" });
        }

        context.Status?.Invoke("Scanning crash dumps");
        var dumps = new CleanSection { Id = "system-dumps", Title = "System crash dumps", Scope = CleanScope.System };
        AddChildren(context, dumps, CleanTargets.Minidumps(paths), age with
        {
            FilesOnly = true,
            NameFilter = CleanTargets.IsDumpFileName,
            LabelPrefix = "Minidump",
        });
        AddDumpFilesRecursive(context, dumps, CleanTargets.LiveKernelReports(paths), age, depth: 1);

        context.Status?.Invoke("Checking MEMORY.DMP");
        var memory = new CleanSection
        {
            Id = "system-memory-dump",
            Title = "Full memory dump (MEMORY.DMP)",
            Scope = CleanScope.System,
            IsOptional = true,
        };
        string memoryDump = CleanTargets.MemoryDump(paths);
        try
        {
            var file = new FileInfo(memoryDump);
            if (file.Exists)
            {
                TryAddCandidate(context, memory, file, paths.WinDir, age with { FilesOnly = true });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            memory.AddSkip(memoryDump, SkipReason.Inaccessible, ex.GetType().Name);
        }

        var sections = new List<CleanSection> { temp, dumps, memory };
        foreach (var section in sections)
        {
            AddSkipNotes(section);
        }

        return sections;
    }

    /// <summary>*.dmp files in LiveKernelReports and its subfolders (WATCHDOG, USBXHCI...); folders themselves are never candidates.</summary>
    private static void AddDumpFilesRecursive(CleanContext context, CleanSection section, string directory, CollectOptions age, int depth)
    {
        if (depth > CleanTargets.LiveKernelReportsMaxDepth || !CleanFs.IsPlainDirectory(directory))
        {
            return;
        }

        foreach (var entry in CleanFs.ListChildren(directory))
        {
            context.Token.ThrowIfCancellationRequested();
            if (entry is FileInfo)
            {
                TryAddCandidate(context, section, entry, directory, age with
                {
                    FilesOnly = true,
                    NameFilter = CleanTargets.IsDumpFileName,
                    LabelPrefix = "Live kernel report",
                });
            }
            else if (!CleanFs.IsLink(entry.Attributes))
            {
                AddDumpFilesRecursive(context, section, entry.FullName, age, depth + 1);
            }
        }
    }
}
