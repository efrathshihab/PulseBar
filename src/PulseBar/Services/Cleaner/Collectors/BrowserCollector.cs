using System.IO;
using PulseBar.Models;

namespace PulseBar.Services.Cleaner.Collectors;

/// <summary>
/// Chromium browsers (Chrome, Edge, Brave, Vivaldi, Opera, Opera GX) and Firefox. A running browser
/// is skipped whole and named in a note. Only cache leaves are collected; cookies, history,
/// logins, extensions and site storage are never touched. Scan only.
/// </summary>
public sealed class BrowserCollector : CollectorBase
{
    public override string Name => "Browsers";

    public override IReadOnlyList<CleanSection> Collect(CleanContext context)
    {
        var caches = new CleanSection { Id = "browsers", Title = "Browser caches" };
        var models = new CleanSection
        {
            Id = "browser-ai-model",
            Title = "Browser on-device AI model (re-downloaded by the browser)",
            IsOptional = true,
        };
        var webAppData = new CleanSection
        {
            Id = "web-app-data",
            Title = "Web app offline data",
            IsOptional = true,
        };
        webAppData.Notes.Add("Installed web apps may need to go online once after cleaning.");
        var skippedRunning = new List<string>();

        foreach (var browser in CleanTargets.ChromiumBrowsers)
        {
            context.Token.ThrowIfCancellationRequested();
            string root = browser.Root(context.Paths);
            if (!Directory.Exists(root))
            {
                continue;
            }

            // Edge often runs in the background (startup boost): that's fine, it is skipped
            if (RunningApps.IsAnyRunning(context.Running, browser.Processes) || RunningApps.HasChromiumLock(root))
            {
                skippedRunning.Add(browser.Name);
                continue;
            }

            context.Status?.Invoke($"Scanning {browser.Name}");
            var owner = new CollectOptions { BlockingProcesses = browser.Processes, ChromiumLockDir = root };

            foreach (var profile in PlainSubdirectories(root).Where(d => CleanTargets.IsChromiumProfileName(d.Name)))
            {
                foreach (string leaf in CleanTargets.ChromiumProfileLeaves)
                {
                    AddChildren(context, caches, Path.Combine(profile.FullName, leaf),
                        owner with { LabelPrefix = $"{browser.Name} {profile.Name} {leaf}" });
                }

                foreach (string leaf in CleanTargets.ChromiumOptionalProfileLeaves)
                {
                    AddChildren(context, webAppData, Path.Combine(profile.FullName, leaf),
                        owner with { LabelPrefix = $"{browser.Name} {profile.Name} web app data" });
                }
            }

            foreach (string leaf in CleanTargets.ChromiumRootLeaves)
            {
                AddChildren(context, caches, Path.Combine(root, leaf),
                    owner with { LabelPrefix = $"{browser.Name} {leaf}" });
            }

            AddChildren(context, models, Path.Combine(root, CleanTargets.ChromiumOptionalModel),
                owner with { LabelPrefix = $"{browser.Name} AI model" });
        }

        CollectFirefox(context, caches, skippedRunning);

        if (skippedRunning.Count > 0)
        {
            string note = $"Skipped running: {string.Join(", ", skippedRunning.Distinct())}";
            caches.Notes.Add(note);
            webAppData.Notes.Add(note);
            models.Notes.Add(note);
        }

        AddSkipNotes(caches);
        AddSkipNotes(webAppData);
        AddSkipNotes(models);
        return [caches, webAppData, models];
    }

    /// <summary>Only %LOCALAPPDATA%\Mozilla\Firefox\Profiles\*\{cache2, startupCache, thumbnails}. Never %APPDATA%\Mozilla.</summary>
    private static void CollectFirefox(CleanContext context, CleanSection section, List<string> skippedRunning)
    {
        string profiles = CleanTargets.FirefoxProfilesRoot(context.Paths);
        if (!Directory.Exists(profiles))
        {
            return;
        }

        if (RunningApps.IsAnyRunning(context.Running, CleanTargets.FirefoxProcesses))
        {
            skippedRunning.Add("Firefox");
            return;
        }

        context.Status?.Invoke("Scanning Firefox");
        foreach (var profile in PlainSubdirectories(profiles))
        {
            foreach (string leaf in CleanTargets.FirefoxLeaves)
            {
                AddChildren(context, section, Path.Combine(profile.FullName, leaf),
                    new CollectOptions { LabelPrefix = $"Firefox {leaf}", BlockingProcesses = CleanTargets.FirefoxProcesses });
            }
        }
    }
}
