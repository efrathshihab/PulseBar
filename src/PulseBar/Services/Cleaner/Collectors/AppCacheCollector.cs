using System.IO;
using PulseBar.Models;

namespace PulseBar.Services.Cleaner.Collectors;

/// <summary>
/// Electron/Chromium desktop apps (top-level folders of %APPDATA% and %LOCALAPPDATA%) and
/// Microsoft Store apps (only AC\INetCache, AC\Temp and TempState). Scan only.
/// </summary>
public sealed class AppCacheCollector : CollectorBase
{
    /// <summary>VS Code's folder is handled by DevCollector (its own leaves and running check).</summary>
    private static readonly HashSet<string> HandledElsewhere = new(StringComparer.OrdinalIgnoreCase) { "Code" };

    public override string Name => "App caches";

    public override IReadOnlyList<CleanSection> Collect(CleanContext context)
    {
        context.Status?.Invoke("Scanning app caches");
        var apps = CollectElectronApps(context);

        context.Status?.Invoke("Scanning Microsoft Store app caches");
        var store = CollectStoreApps(context);

        return [apps, store];
    }

    private static CleanSection CollectElectronApps(CleanContext context)
    {
        var section = new CleanSection { Id = "apps", Title = "App caches (Electron/Chromium apps)" };
        var skippedRunning = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string appBase in new[] { context.Paths.RoamingAppData, context.Paths.LocalAppData })
        {
            foreach (var appDir in PlainSubdirectories(appBase))
            {
                context.Token.ThrowIfCancellationRequested();
                string name = appDir.Name;
                if (CleanTargets.ElectronExcludedDirs.Contains(name) || HandledElsewhere.Contains(name) ||
                    context.Guard.IsProtected(appDir.FullName) ||
                    !SafetyGuard.HasChromiumMarker(appDir.FullName))
                {
                    continue;
                }

                // Folder name vs process name (NexaBar's dir_belongs_to_running_app), plus Chromium's
                // lockfile, which exists only while the app runs even if its process has another name
                if (RunningApps.DirBelongsToRunningApp(name, context.Running) || RunningApps.HasChromiumLock(appDir.FullName))
                {
                    if (CleanTargets.ElectronLeaves.Any(leaf => Directory.Exists(Path.Combine(appDir.FullName, leaf))))
                    {
                        skippedRunning.Add(name);
                    }

                    continue;
                }

                foreach (string leaf in CleanTargets.ElectronLeaves)
                {
                    AddChildren(context, section, Path.Combine(appDir.FullName, leaf), new CollectOptions
                    {
                        LabelPrefix = $"{name} {leaf}",
                        OwnerDirName = name,
                        ChromiumLockDir = appDir.FullName,
                    });
                }
            }
        }

        if (skippedRunning.Count > 0)
        {
            section.Notes.Add($"Skipped running: {string.Join(", ", skippedRunning)}");
        }

        AddSkipNotes(section);
        return section;
    }

    /// <summary>Never LocalCache, LocalState, RoamingState or Settings (e.g. Store Python keeps site-packages in LocalCache).</summary>
    private static CleanSection CollectStoreApps(CleanContext context)
    {
        var section = new CleanSection { Id = "store", Title = "Microsoft Store app caches" };
        string packages = CleanTargets.PackagesRoot(context.Paths);
        var skippedRunning = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var package in PlainSubdirectories(packages))
        {
            context.Token.ThrowIfCancellationRequested();

            // Windows shell/system packages (Start menu, Settings, Search, WSL...) are never cleaned
            if (CleanTargets.IsShellPackage(package.Name) || context.Guard.IsProtected(package.FullName))
            {
                continue;
            }

            // "Microsoft.WindowsStore_8wekyb3d8bbwe" shows as "Microsoft.WindowsStore"
            string shortName = package.Name.Split('_')[0];
            if (context.RunningPackages.Contains(package.Name))
            {
                if (CleanTargets.StoreAppLeaves.Any(leaf => Directory.Exists(Path.Combine(package.FullName, leaf))))
                {
                    skippedRunning.Add(shortName);
                }

                continue;
            }

            foreach (string leaf in CleanTargets.StoreAppLeaves)
            {
                AddChildren(context, section, Path.Combine(package.FullName, leaf),
                    new CollectOptions { LabelPrefix = shortName, PackageFamily = package.Name });
            }
        }

        if (skippedRunning.Count > 0)
        {
            section.Notes.Add($"Skipped running: {string.Join(", ", skippedRunning)}");
        }

        AddSkipNotes(section);
        return section;
    }
}
