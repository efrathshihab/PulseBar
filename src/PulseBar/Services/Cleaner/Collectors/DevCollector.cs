using System.IO;
using PulseBar.Models;

namespace PulseBar.Services.Cleaner.Collectors;

/// <summary>
/// Developer caches (npm, pip, uv, Yarn, Go, Electron, node-gyp, NuGet HTTP, Cargo, rustup, Gradle),
/// VS Code caches, and editor extensions listed in .obsolete (like NexaBar dev.rs). Scan only.
/// Each cache is collected only if its folder exists; locked files are skipped at delete time.
/// </summary>
public sealed class DevCollector : CollectorBase
{
    public override string Name => "Developer caches";

    public override IReadOnlyList<CleanSection> Collect(CleanContext context)
    {
        var section = new CleanSection { Id = "dev", Title = "Developer caches" };
        var paths = context.Paths;

        context.Status?.Invoke("Scanning developer caches");
        foreach (var cache in CleanTargets.DevCaches(paths))
        {
            context.Token.ThrowIfCancellationRequested();
            if (!Directory.Exists(cache.Path))
            {
                continue;
            }

            // Gradle: a build or daemon may be using cache files that aren't locked
            if (RunningApps.IsAnyRunning(context.Running, cache.BlockingProcesses))
            {
                section.Notes.Add($"Skipped {cache.Label} caches while Java/{cache.Label} is running");
                continue;
            }

            AddChildren(context, section, cache.Path,
                new CollectOptions { LabelPrefix = cache.Label, BlockingProcesses = cache.BlockingProcesses });
        }

        CollectVsCode(context, section);
        CollectObsoleteExtensions(context, section);

        AddSkipNotes(section);
        return [section];
    }

    private static void CollectVsCode(CleanContext context, CleanSection section)
    {
        string root = CleanTargets.VsCodeRoot(context.Paths);
        if (!Directory.Exists(root))
        {
            return;
        }

        if (RunningApps.IsAnyRunning(context.Running, CleanTargets.VsCodeProcesses))
        {
            section.Notes.Add("Skipped VS Code caches while VS Code is running");
            return;
        }

        context.Status?.Invoke("Scanning VS Code");
        foreach (string leaf in CleanTargets.VsCodeLeaves)
        {
            AddChildren(context, section, Path.Combine(root, leaf),
                new CollectOptions { LabelPrefix = $"VS Code {leaf}", BlockingProcesses = CleanTargets.VsCodeProcesses });
        }
    }

    /// <summary>
    /// Only folders that pass every ObsoleteExtensions rule (listed as true in .obsolete, a newer
    /// installed version, not referenced in extensions.json); skipped while the editor runs.
    /// </summary>
    private static void CollectObsoleteExtensions(CleanContext context, CleanSection section)
    {
        foreach (var editor in CleanTargets.Editors(context.Paths))
        {
            context.Token.ThrowIfCancellationRequested();
            string obsoleteFile = Path.Combine(editor.ExtensionsRoot, ObsoleteExtensions.FileName);
            if (!File.Exists(obsoleteFile))
            {
                continue;
            }

            if (RunningApps.IsAnyRunning(context.Running, editor.Processes))
            {
                section.Notes.Add($"Skipped {editor.Name} obsolete extensions while {editor.Name} is running");
                continue;
            }

            var snapshot = ObsoleteExtensions.Inspect(editor.ExtensionsRoot);
            foreach (var entry in CleanFs.ListChildren(editor.ExtensionsRoot))
            {
                if (entry is not DirectoryInfo || !snapshot.Obsolete.Contains(entry.Name))
                {
                    continue;
                }

                if (!snapshot.Verify(entry.Name, out string reason))
                {
                    section.Notes.Add($"Kept {editor.Name} extension {entry.Name}: {reason}");
                    continue;
                }

                TryAddCandidate(context, section, entry, editor.ExtensionsRoot, new CollectOptions
                {
                    LabelPrefix = $"{editor.Name} obsolete extension",
                    BlockingProcesses = editor.Processes,
                });
            }
        }
    }
}
