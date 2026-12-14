using System.IO;
using PulseBar.Models;
using PulseBar.Services.Cleaner;
using PulseBar.Services.Cleaner.Collectors;
using Xunit;

namespace PulseBar.Tests.Cleaner;

/// <summary>Scans of a sandbox layout. Scan never deletes; the dry-run test proves it by counting files.</summary>
public class CollectorTests
{
    private static readonly IReadOnlySet<string> NothingRunning = new HashSet<string>();

    private static CleanerService Service(CleanerSandbox box, IReadOnlySet<string>? running = null, IReadOnlySet<string>? packages = null) =>
        new(box.Paths, () => running ?? NothingRunning, () => DateTime.UtcNow, log: _ => { },
            runningPackagesSnapshot: () => packages ?? NothingRunning);

    private static async Task<CleanScanResult> ScanAsync(CleanerSandbox box, IReadOnlySet<string>? running = null, IReadOnlySet<string>? packages = null) =>
        await Service(box, running, packages).ScanAsync(token: TestContext.Current.CancellationToken);

    private static CleanSection Section(CleanScanResult result, string id) => result.Sections.Single(s => s.Id == id);

    private static List<string> CandidatePaths(CleanScanResult result) =>
        result.Sections.SelectMany(s => s.Candidates).Select(c => c.Path).ToList();

    // ---------------------------------------------------------------- age rules

    [Fact]
    public async Task Temp_CollectsOnlyEntriesOlderThan24h()
    {
        using var box = new CleanerSandbox();
        string old = box.File(box.Temp("old.tmp"), 100, TimeSpan.FromHours(30));
        string fresh = box.File(box.Temp("fresh.tmp"), 100, TimeSpan.FromHours(2));

        // A folder whose own time is old but holds a file written an hour ago: kept
        string busyDir = box.Temp("busy");
        box.File(Path.Combine(busyDir, "deep", "new.bin"), 100, TimeSpan.FromHours(1));
        CleanerSandbox.SetAge(Path.Combine(busyDir, "deep"), CleanerSandbox.Old);
        CleanerSandbox.SetAge(busyDir, CleanerSandbox.Old);

        // An old folder tree: collected as one item
        string oldDir = box.Temp("oldtree");
        box.File(Path.Combine(oldDir, "a.bin"), 10);
        box.File(Path.Combine(oldDir, "sub", "b.bin"), 20);
        CleanerSandbox.AgeTree(oldDir, CleanerSandbox.Old);

        // Extracted from an archive: old write time but created just now: kept
        string extracted = box.File(box.Temp("extracted.txt"), 10, CleanerSandbox.Old);
        File.SetCreationTimeUtc(extracted, DateTime.UtcNow);

        var result = await ScanAsync(box);
        var temp = Section(result, "temp");
        var paths = temp.Candidates.Select(c => c.Path).ToList();

        Assert.Contains(old, paths);
        Assert.Contains(oldDir, paths);
        Assert.DoesNotContain(fresh, paths);
        Assert.DoesNotContain(busyDir, paths);
        Assert.DoesNotContain(extracted, paths);
        Assert.Equal(30UL, temp.Candidates.Single(c => c.Path == oldDir).Bytes);
        Assert.Equal(3, temp.SkipCount(SkipReason.TooRecent));
    }

    [Fact]
    public async Task GpuCache_WithAnyRecentFile_IsSkippedWhole()
    {
        using var box = new CleanerSandbox();
        string d3d = box.Local("D3DSCache");
        box.File(Path.Combine(d3d, "a", "shader.bin"), 500);
        CleanerSandbox.AgeTree(d3d, CleanerSandbox.Old);

        string nv = box.Local(@"NVIDIA\DXCache");
        box.File(Path.Combine(nv, "old.bin"), 500);
        box.File(Path.Combine(nv, "new.bin"), 500, TimeSpan.FromHours(3));

        var gpu = Section(await ScanAsync(box), "gpu");

        Assert.Contains(gpu.Candidates, c => c.Path == Path.Combine(d3d, "a"));
        Assert.DoesNotContain(gpu.Candidates, c => c.Path.StartsWith(nv, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(gpu.Notes, n => n.Contains("NVIDIA DX"));
    }

    [Fact]
    public async Task PartialDownloads_OldUnlockedOnly()
    {
        using var box = new CleanerSandbox();
        string downloads = box.Paths.Downloads!;
        string ok = box.File(Path.Combine(downloads, "ok.crdownload"), 1000);
        string part = box.File(Path.Combine(downloads, "video.part"), 1000);
        string fresh = box.File(Path.Combine(downloads, "fresh.crdownload"), 1000, TimeSpan.FromHours(2));
        string locked = box.File(Path.Combine(downloads, "locked.partial"), 1000);
        string normal = box.File(Path.Combine(downloads, "report.pdf"), 1000);
        string nested = box.File(Path.Combine(downloads, "sub", "inner.crdownload"), 1000);

        CleanScanResult result;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await ScanAsync(box);
        }

        var section = Section(result, "downloads");
        var paths = section.Candidates.Select(c => c.Path).ToList();
        Assert.Contains(ok, paths);
        Assert.Contains(part, paths);
        Assert.DoesNotContain(fresh, paths);
        Assert.DoesNotContain(locked, paths);
        Assert.DoesNotContain(normal, paths);
        Assert.DoesNotContain(nested, paths);
        Assert.Equal(1, section.SkipCount(SkipReason.InUse));
        Assert.Contains(section.Notes, n => n.Contains("in-use"));
    }

    // ---------------------------------------------------------------- links and placeholders

    [Fact]
    public async Task Junctions_AreNeverCollectedOrMeasured()
    {
        using var box = new CleanerSandbox();
        string outside = box.At("outside_secret");
        string secret = box.File(Path.Combine(outside, "keep.txt"), 4096);

        // A junction directly in the cache root, and one nested inside an old folder
        box.Junction(box.Temp("linked_secret"), outside);
        string tree = box.Temp("tree");
        box.File(Path.Combine(tree, "own.bin"), 8);
        box.Junction(Path.Combine(tree, "nested_link"), outside);
        CleanerSandbox.AgeTree(tree, CleanerSandbox.Old);
        CleanerSandbox.AgeTree(outside, CleanerSandbox.Old);

        var temp = Section(await ScanAsync(box), "temp");

        Assert.DoesNotContain(temp.Candidates, c => c.Path.EndsWith("linked_secret", StringComparison.OrdinalIgnoreCase));
        var treeItem = Assert.Single(temp.Candidates, c => c.Path == tree);
        Assert.Equal(8UL, treeItem.Bytes); // The 4096-byte file behind the junction is not counted
        Assert.Equal(1, treeItem.FileCount);
        Assert.Equal(2, temp.SkipCount(SkipReason.Link));
        Assert.True(File.Exists(secret));
    }

    [Fact]
    public async Task CloudPlaceholder_IsNotCollected()
    {
        using var box = new CleanerSandbox();
        string file = box.File(box.Temp("cloud.txt"));
        File.SetAttributes(file, FileAttributes.Offline);

        var temp = Section(await ScanAsync(box), "temp");

        Assert.Empty(temp.Candidates);
        Assert.Equal(1, temp.SkipCount(SkipReason.CloudPlaceholder));
    }

    // ---------------------------------------------------------------- browsers

    private static string BuildChrome(CleanerSandbox box)
    {
        string userData = box.Local(@"Google\Chrome\User Data");
        box.File(Path.Combine(userData, @"Default\Cache\Cache_Data\f_000001"), 1000);
        box.File(Path.Combine(userData, @"Profile 1\GPUCache\data_0"), 200);
        box.File(Path.Combine(userData, @"Default\Network\Cookies"), 50);
        box.File(Path.Combine(userData, @"Default\History"), 50);
        box.File(Path.Combine(userData, @"Default\Extensions\abc\1.0\manifest.json"), 50);
        box.File(Path.Combine(userData, @"Default\Service Worker\ScriptCache\x"), 50);
        box.File(Path.Combine(userData, @"Default\Service Worker\CacheStorage\origin\x"), 300);
        box.File(Path.Combine(userData, @"NotAProfile\Cache\x"), 50);
        box.File(Path.Combine(userData, @"ShaderCache\data_1"), 100);
        box.File(Path.Combine(userData, @"OptGuideOnDeviceModel\2024.1.1\weights.bin"), 5000);
        box.File(Path.Combine(userData, "Local State"), 50);
        return userData;
    }

    [Fact]
    public async Task Chrome_CollectsOnlyCacheLeaves_AndModelIsOptional()
    {
        using var box = new CleanerSandbox();
        string userData = BuildChrome(box);

        var result = await ScanAsync(box);
        var browsers = Section(result, "browsers");
        var model = Section(result, "browser-ai-model");
        var webApps = Section(result, "web-app-data");
        var paths = browsers.Candidates.Select(c => c.Path).ToList();

        Assert.Contains(Path.Combine(userData, @"Default\Cache\Cache_Data"), paths);
        Assert.Contains(Path.Combine(userData, @"Profile 1\GPUCache\data_0"), paths);
        Assert.DoesNotContain(paths, p => p.Contains("CacheStorage"));

        // Service Worker CacheStorage: its own optional group, off by default, with a note
        Assert.True(webApps.IsOptional);
        Assert.False(webApps.SelectedByDefault);
        Assert.Equal(Path.Combine(userData, @"Default\Service Worker\CacheStorage\origin"), Assert.Single(webApps.Candidates).Path);
        Assert.Contains(webApps.Notes, n => n.Contains("go online once"));
        Assert.Contains(Path.Combine(userData, @"ShaderCache\data_1"), paths);
        Assert.DoesNotContain(paths, p => p.Contains("Network") || p.Contains("History") || p.Contains("Extensions") ||
                                          p.Contains("ScriptCache") || p.Contains("NotAProfile") || p.Contains("Local State"));

        Assert.True(model.IsOptional);
        Assert.False(model.SelectedByDefault);
        Assert.Single(model.Candidates);
        Assert.False(browsers.IsOptional);
    }

    [Fact]
    public async Task RunningChrome_IsSkippedWithNote()
    {
        using var box = new CleanerSandbox();
        BuildChrome(box);

        var result = await ScanAsync(box, new HashSet<string> { "chrome" });
        var browsers = Section(result, "browsers");

        Assert.Empty(browsers.Candidates);
        Assert.Empty(Section(result, "browser-ai-model").Candidates);
        Assert.Empty(Section(result, "web-app-data").Candidates);
        Assert.Contains("Skipped running: Chrome", browsers.Notes);
    }

    [Fact]
    public async Task BrowserWithChromiumLockfile_IsSkipped()
    {
        using var box = new CleanerSandbox();
        string edge = box.Local(@"Microsoft\Edge\User Data");
        box.File(Path.Combine(edge, @"Default\Cache\Cache_Data\f_1"), 100);
        box.File(Path.Combine(edge, "lockfile"), 0);

        var browsers = Section(await ScanAsync(box), "browsers");

        Assert.Empty(browsers.Candidates);
        Assert.Contains("Skipped running: Edge", browsers.Notes);
    }

    [Fact]
    public async Task Firefox_OnlyLocalCacheFolders_NeverRoamingProfile()
    {
        using var box = new CleanerSandbox();
        string localProfile = box.Local(@"Mozilla\Firefox\Profiles\abc.default-release");
        box.File(Path.Combine(localProfile, @"cache2\entries\E1"), 700);
        box.File(Path.Combine(localProfile, @"startupCache\startupCache.8.little"), 70);
        box.File(Path.Combine(localProfile, @"safebrowsing\x"), 70);
        box.File(box.Roaming(@"Mozilla\Firefox\Profiles\abc.default-release\places.sqlite"), 700);
        box.File(box.Roaming(@"Mozilla\Firefox\Profiles\abc.default-release\cache2\x"), 700);

        var result = await ScanAsync(box);
        var paths = CandidatePaths(result);

        Assert.Contains(Path.Combine(localProfile, @"cache2\entries"), paths);
        Assert.Contains(Path.Combine(localProfile, @"startupCache\startupCache.8.little"), paths);
        Assert.DoesNotContain(paths, p => p.Contains("safebrowsing"));
        Assert.DoesNotContain(paths, p => p.StartsWith(box.Roaming("Mozilla"), StringComparison.OrdinalIgnoreCase));

        var running = await ScanAsync(box, new HashSet<string> { "firefox" });
        Assert.DoesNotContain(CandidatePaths(running), p => p.Contains("Mozilla"));
        Assert.Contains("Skipped running: Firefox", Section(running, "browsers").Notes);
    }

    // ---------------------------------------------------------------- apps

    [Fact]
    public async Task ElectronApps_NeedChromiumMarker_AndAreSkippedWhileRunning()
    {
        using var box = new CleanerSandbox();
        string slack = box.Roaming("Slack");
        box.File(Path.Combine(slack, @"Code Cache\js\index"), 300);
        box.File(Path.Combine(slack, @"Cache\Cache_Data\f_1"), 300);
        box.File(Path.Combine(slack, @"Local Storage\leveldb\x.ldb"), 300);
        box.File(Path.Combine(slack, @"logs\main.log"), 300);
        box.File(Path.Combine(slack, "Preferences"), 30);

        box.File(box.Roaming(@"PlainApp\Cache\x"), 300); // Only named Cache: not Chromium-based
        box.File(box.Local(@"Discord\GPUCache\data_0"), 300);
        box.File(box.Local(@"Discord\lockfile"), 0); // Running under another process name

        var result = await ScanAsync(box);
        var apps = Section(result, "apps");
        var paths = apps.Candidates.Select(c => c.Path).ToList();

        Assert.Contains(Path.Combine(slack, @"Code Cache\js"), paths);
        Assert.Contains(Path.Combine(slack, @"Cache\Cache_Data"), paths);
        Assert.Contains(Path.Combine(slack, @"logs\main.log"), paths);
        Assert.DoesNotContain(paths, p => p.Contains("Local Storage") || p.Contains("Preferences"));
        Assert.DoesNotContain(paths, p => p.Contains("PlainApp") || p.Contains("Discord"));
        Assert.Contains(apps.Notes, n => n.Contains("Discord"));

        var running = Section(await ScanAsync(box, new HashSet<string> { "slack" }), "apps");
        Assert.DoesNotContain(running.Candidates, c => c.Path.Contains("Slack"));
        Assert.Contains(running.Notes, n => n.Contains("Slack"));
    }

    [Fact]
    public async Task StoreApps_OnlyTempAndInetCache()
    {
        using var box = new CleanerSandbox();
        string pkg = box.Local(@"Packages\Contoso.App_8wekyb3d8bbwe");
        box.File(Path.Combine(pkg, @"TempState\t.tmp"), 100);
        box.File(Path.Combine(pkg, @"AC\INetCache\x"), 100);
        box.File(Path.Combine(pkg, @"AC\Temp\y"), 100);
        box.File(Path.Combine(pkg, @"LocalCache\local-packages\site-packages\x.py"), 100);
        box.File(Path.Combine(pkg, @"LocalState\db.sqlite"), 100);
        box.File(Path.Combine(pkg, @"RoamingState\x"), 100);
        box.File(Path.Combine(pkg, @"Settings\settings.dat"), 100);
        box.File(box.Local(@"Packages\CanonicalGroupLimited.Ubuntu_79rhkp1fndgsc\TempState\x"), 100);

        var store = Section(await ScanAsync(box), "store");
        var paths = store.Candidates.Select(c => c.Path).ToList();

        Assert.Equal(3, paths.Count);
        Assert.Contains(Path.Combine(pkg, @"TempState\t.tmp"), paths);
        Assert.Contains(Path.Combine(pkg, @"AC\INetCache\x"), paths);
        Assert.Contains(Path.Combine(pkg, @"AC\Temp\y"), paths);
        Assert.Equal("Contoso.App: t.tmp", store.Candidates.Single(c => c.Path.EndsWith("t.tmp")).DisplayName);
    }

    [Theory]
    [InlineData("Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy")]
    [InlineData("Microsoft.Windows.ShellExperienceHost_cw5n1h2txyewy")]
    [InlineData("Microsoft.Windows.Search_cw5n1h2txyewy")]
    [InlineData("MicrosoftWindows.Client.CBS_cw5n1h2txyewy")]
    [InlineData("MicrosoftWindows.Client.WebExperience_cw5n1h2txyewy")]
    [InlineData("windows.immersivecontrolpanel_cw5n1h2txyewy")]
    [InlineData("Microsoft.AAD.BrokerPlugin_cw5n1h2txyewy")]
    [InlineData("MicrosoftCorporationII.WindowsSubsystemForLinux_8wekyb3d8bbwe")]
    [InlineData("c5e2524a-ea46-4f67-841f-6a9465d9d515_cw5n1h2txyewy")]
    public async Task StoreApps_ShellPackagesAreNeverCleaned(string package)
    {
        using var box = new CleanerSandbox();
        string temp = box.File(box.Local($@"Packages\{package}\TempState\cache.bin"), 100);
        var guard = new SafetyGuard(box.Paths, CleanScope.User);

        Assert.True(CleanTargets.IsShellPackage(package));
        Assert.False(guard.IsAllowlisted(temp));
        Assert.Empty(Section(await ScanAsync(box), "store").Candidates);
    }

    [Fact]
    public async Task StoreApps_RunningPackageIsSkipped()
    {
        using var box = new CleanerSandbox();
        box.File(box.Local(@"Packages\Microsoft.WindowsCalculator_8wekyb3d8bbwe\TempState\x"), 100);
        box.File(box.Local(@"Packages\Contoso.Idle_abc123\TempState\y"), 100);

        var store = Section(await ScanAsync(box, packages: new HashSet<string> { "Microsoft.WindowsCalculator_8wekyb3d8bbwe" }), "store");

        var item = Assert.Single(store.Candidates);
        Assert.Contains("Contoso.Idle", item.Path);
        Assert.Contains("Skipped running: Microsoft.WindowsCalculator", store.Notes);
        Assert.False(CleanTargets.IsShellPackage("Microsoft.WindowsCalculator_8wekyb3d8bbwe"));
        Assert.False(CleanTargets.IsShellPackage("Microsoft.WindowsStore_8wekyb3d8bbwe"));
    }

    [Fact]
    public async Task InternetCache_ExcludesOutlookAttachments()
    {
        using var box = new CleanerSandbox();
        string inet = box.Local(@"Microsoft\Windows\INetCache");
        box.File(Path.Combine(inet, @"IE\ABC\x.htm"), 100);
        box.File(Path.Combine(inet, @"Content.Outlook\Q1W2E3\invoice.pdf"), 100);

        var section = Section(await ScanAsync(box), "inetcache");

        var item = Assert.Single(section.Candidates);
        Assert.Equal(Path.Combine(inet, "IE"), item.Path);
    }

    // ---------------------------------------------------------------- developer

    [Fact]
    public async Task DevCaches_CollectedOnlyWhereTheyExist()
    {
        using var box = new CleanerSandbox();
        box.File(box.Local(@"npm-cache\_cacache\content-v2\sha512\x"), 100);
        box.File(box.Local(@"npm-cache\_logs\debug.log"), 100);
        box.File(Path.Combine(box.Profile, @".cargo\registry\cache\index\serde.crate"), 100);
        box.File(Path.Combine(box.Profile, @".cargo\registry\src\index\serde\lib.rs"), 100);
        box.File(Path.Combine(box.Profile, @".nuget\packages\newtonsoft.json\x.nupkg"), 100);

        var dev = Section(await ScanAsync(box), "dev");
        var paths = dev.Candidates.Select(c => c.Path).ToList();

        Assert.Contains(box.Local(@"npm-cache\_cacache\content-v2"), paths);
        Assert.Contains(box.Local(@"npm-cache\_logs\debug.log"), paths);
        Assert.Contains(Path.Combine(box.Profile, @".cargo\registry\cache\index"), paths);
        Assert.DoesNotContain(paths, p => p.Contains(@"registry\src") || p.Contains(".nuget"));
    }

    [Fact]
    public async Task UvCache_IsNotATarget()
    {
        using var box = new CleanerSandbox();
        string uv = box.File(box.Local(@"uv\cache\archive-v0\abc\pkg\x.py"), 100);
        var guard = new SafetyGuard(box.Paths, CleanScope.User);

        Assert.False(guard.IsAllowlisted(uv));
        Assert.DoesNotContain(CandidatePaths(await ScanAsync(box)), p => p.Contains(@"\uv\"));
    }

    [Theory]
    [InlineData("java")]
    [InlineData("javaw")]
    [InlineData("gradle")]
    public async Task GradleCaches_SkippedWhileJavaOrGradleRuns(string process)
    {
        using var box = new CleanerSandbox();
        box.File(Path.Combine(box.Profile, @".gradle\caches\modules-2\files-2.1\x.jar"), 100);
        box.File(box.Local(@"npm-cache\_logs\debug.log"), 100);

        var idle = Section(await ScanAsync(box), "dev");
        Assert.Contains(idle.Candidates, c => c.Path.Contains(".gradle"));

        var busy = Section(await ScanAsync(box, new HashSet<string> { process }), "dev");
        Assert.DoesNotContain(busy.Candidates, c => c.Path.Contains(".gradle"));
        Assert.Contains(busy.Candidates, c => c.Path.Contains("npm-cache")); // Other caches still scanned
        Assert.Contains(busy.Notes, n => n.Contains("Gradle"));
    }

    /// <summary>Builds an extensions folder: one sub-folder per name, .obsolete, and (if given) extensions.json.</summary>
    internal static string BuildExtensions(CleanerSandbox box, string relativeRoot, string[] folders, string obsoleteJson, string? manifestJson)
    {
        string root = Path.Combine(box.Profile, relativeRoot);
        foreach (string folder in folders)
        {
            box.File(Path.Combine(root, folder, "package.json"), 100);
        }

        File.WriteAllText(Path.Combine(root, ".obsolete"), obsoleteJson);
        if (manifestJson is not null)
        {
            File.WriteAllText(Path.Combine(root, "extensions.json"), manifestJson);
        }

        return root;
    }

    /// <summary>An extensions.json like VS Code writes, referencing these folders (half by relativeLocation, half by location only).</summary>
    internal static string Manifest(string root, params string[] folders) =>
        System.Text.Json.JsonSerializer.Serialize(folders.Select((folder, i) => i % 2 == 0
            ? (object)new
            {
                identifier = new { id = folder[..folder.LastIndexOf('-')] },
                location = new { mid = 1, fsPath = Path.Combine(root, folder), path = "/" + Path.Combine(root, folder).Replace('\\', '/'), scheme = "file" },
                relativeLocation = folder,
            }
            : new
            {
                identifier = new { id = folder[..folder.LastIndexOf('-')] },
                location = new { mid = 1, path = "/" + Path.Combine(root, folder).Replace('\\', '/'), scheme = "file" },
            }));

    [Theory]
    [InlineData(".vscode\\extensions", "pub.ext-1.0.0", "pub.ext-1.2.0")]
    [InlineData(".cursor\\extensions", "pub.ext-1.0.0", "pub.ext-1.2.0")]
    [InlineData(".vscode\\extensions", "ms-dotnettools.csharp-2.160.4-win32-x64", "ms-dotnettools.csharp-2.161.0-win32-x64")]
    [InlineData(".vscode\\extensions", "rust-lang.rust-analyzer-0.3.1", "rust-lang.rust-analyzer-0.3.10")]
    public async Task ObsoleteExtension_WithNewerInstalledVersion_IsCandidate(string relativeRoot, string old, string newer)
    {
        using var box = new CleanerSandbox();
        string root = Path.Combine(box.Profile, relativeRoot);
        BuildExtensions(box, relativeRoot, [old, newer, "other.tool-1.0.0"], $$"""{"{{old}}":true}""", Manifest(root, newer, "other.tool-1.0.0"));
        box.File(Path.Combine(box.Profile, @".cursor\mcp.json"), 100);

        var dev = Section(await ScanAsync(box), "dev");

        var item = Assert.Single(dev.Candidates);
        Assert.Equal(Path.Combine(root, old), item.Path);
    }

    [Theory]
    [InlineData("no newer version installed", new[] { "pub.ext-1.0.0" }, new[] { "pub.ext-1.0.0" }, new[] { "other.x-1.0.0" }, "no newer installed version")]
    [InlineData("newer not in extensions.json", new[] { "pub.ext-1.0.0", "pub.ext-1.2.0" }, new[] { "pub.ext-1.0.0" }, new string[0], "no newer installed version")]
    [InlineData("newer is obsolete too", new[] { "pub.ext-1.0.0", "pub.ext-1.2.0" }, new[] { "pub.ext-1.0.0", "pub.ext-1.2.0" }, new[] { "pub.ext-1.2.0" }, "no newer installed version")]
    [InlineData("only an older version", new[] { "pub.ext-1.0.0", "pub.ext-0.9.0" }, new[] { "pub.ext-1.0.0" }, new[] { "pub.ext-0.9.0" }, "no newer installed version")]
    [InlineData("newer version of another ID", new[] { "pub.ext-1.0.0", "pub.extra-2.0.0" }, new[] { "pub.ext-1.0.0" }, new[] { "pub.extra-2.0.0" }, "no newer installed version")]
    [InlineData("still referenced", new[] { "pub.ext-1.0.0", "pub.ext-1.2.0" }, new[] { "pub.ext-1.0.0" }, new[] { "pub.ext-1.0.0", "pub.ext-1.2.0" }, "still referenced in extensions.json")]
    [InlineData("unrecognized name", new[] { "weird_folder", "pub.ext-1.2.0" }, new[] { "weird_folder" }, new[] { "pub.ext-1.2.0" }, "unrecognized folder name")]
    public async Task ObsoleteExtension_FailingAnyCheck_IsKeptWithNote(string because, string[] folders, string[] obsolete, string[] referenced, string reason)
    {
        using var box = new CleanerSandbox();
        string root = Path.Combine(box.Profile, @".vscode\extensions");
        string obsoleteJson = "{" + string.Join(",", obsolete.Select(o => $"\"{o}\":true")) + "}";
        BuildExtensions(box, @".vscode\extensions", folders, obsoleteJson, Manifest(root, referenced));

        var dev = Section(await ScanAsync(box), "dev");

        Assert.True(dev.Candidates.Count == 0, because);
        Assert.Contains(dev.Notes, n => n.Contains("Kept VS Code extension") && n.Contains(reason));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("{\"not\":\"an array\"}")]
    public async Task ObsoleteExtension_WithoutReadableExtensionsJson_IsKept(string? manifest)
    {
        using var box = new CleanerSandbox();
        BuildExtensions(box, @".vscode\extensions", ["pub.ext-1.0.0", "pub.ext-1.2.0"], """{"pub.ext-1.0.0":true}""", manifest);

        var dev = Section(await ScanAsync(box), "dev");

        Assert.Empty(dev.Candidates);
        Assert.Contains(dev.Notes, n => n.Contains("extensions.json missing or unreadable"));
    }

    [Fact]
    public async Task ObsoleteExtension_UnsafeNamesAndRunningEditors_AreSkipped()
    {
        using var box = new CleanerSandbox();
        string root = Path.Combine(box.Profile, @".vscode\extensions");
        BuildExtensions(box, @".vscode\extensions", ["pub.ext-1.0.0", "pub.ext-1.2.0"],
            """{"pub.ext-1.0.0":true,"..\\..\\Documents":true,"a/b":true,"pub.ext-1.2.0":false}""", Manifest(root, "pub.ext-1.2.0"));
        string cursor = Path.Combine(box.Profile, @".cursor\extensions");
        BuildExtensions(box, @".cursor\extensions", ["c.ext-1.0.0", "c.ext-2.0.0"], """{"c.ext-1.0.0":true}""", Manifest(cursor, "c.ext-2.0.0"));

        var idle = Section(await ScanAsync(box), "dev");
        Assert.Equal(2, idle.Candidates.Count);
        Assert.Contains(idle.Candidates, c => c.Path == Path.Combine(root, "pub.ext-1.0.0"));
        Assert.Contains(idle.Candidates, c => c.Path == Path.Combine(cursor, "c.ext-1.0.0"));

        var running = Section(await ScanAsync(box, new HashSet<string> { "code", "cursor" }), "dev");
        Assert.Empty(running.Candidates);
        Assert.Contains(running.Notes, n => n.Contains("VS Code"));
        Assert.Contains(running.Notes, n => n.Contains("Cursor"));
    }

    [Fact]
    public async Task ZeroByteItems_AreIgnored()
    {
        using var box = new CleanerSandbox();
        box.File(box.Temp("empty.tmp"), 0);
        box.File(box.Temp(@"emptydir\zero.bin"), 0);
        CleanerSandbox.AgeTree(box.Temp("emptydir"), CleanerSandbox.Old);
        box.File(box.Local(@"Packages\Contoso.App_abc\AC\INetCache\container.dat"), 0);
        string real = box.File(box.Temp("real.tmp"), 10);

        var result = await ScanAsync(box);

        Assert.Equal(real, Assert.Single(CandidatePaths(result)));
    }

    [Fact]
    public async Task VsCodeCaches_SkippedWhileRunning()
    {
        using var box = new CleanerSandbox();
        box.File(box.Roaming(@"Code\Cache\Cache_Data\f_1"), 100);
        box.File(box.Roaming(@"Code\CachedExtensionVSIXs\x.vsix"), 100);
        box.File(box.Roaming(@"Code\User\settings.json"), 100);

        var idle = Section(await ScanAsync(box), "dev");
        Assert.Equal(2, idle.Candidates.Count);
        Assert.DoesNotContain(idle.Candidates, c => c.Path.Contains(@"\User\"));

        var running = Section(await ScanAsync(box, new HashSet<string> { "code" }), "dev");
        Assert.Empty(running.Candidates);
        Assert.Empty(Section(await ScanAsync(box, new HashSet<string> { "code" }), "apps").Candidates);
    }

    // ---------------------------------------------------------------- system collector

    [Fact]
    public async Task SystemScan_OnlySystemTargetsOlderThan7Days()
    {
        using var box = new CleanerSandbox();
        string win = box.Paths.WinDir;
        string oldLog = box.File(Path.Combine(win, @"Temp\old.log"), 100, TimeSpan.FromDays(8));
        string newLog = box.File(Path.Combine(win, @"Temp\new.log"), 100, TimeSpan.FromDays(3));
        string dump = box.File(Path.Combine(win, @"Minidump\121524-1.dmp"), 100, TimeSpan.FromDays(8));
        string notDump = box.File(Path.Combine(win, @"Minidump\notes.txt"), 100, TimeSpan.FromDays(8));
        string lkr = box.File(Path.Combine(win, @"LiveKernelReports\WATCHDOG\w.dmp"), 100, TimeSpan.FromDays(8));
        string lkrOther = box.File(Path.Combine(win, @"LiveKernelReports\WATCHDOG\w.txt"), 100, TimeSpan.FromDays(8));
        string memory = box.File(Path.Combine(win, "MEMORY.DMP"), 100, TimeSpan.FromDays(8));
        string wer = box.Dir(box.At(@"ProgramData\Microsoft\Windows\WER\ReportArchive\AppCrash_x"));
        box.File(Path.Combine(wer, "Report.wer"), 100, TimeSpan.FromDays(8));
        CleanerSandbox.AgeTree(wer, TimeSpan.FromDays(8));
        string userTemp = box.File(box.Temp("user.tmp"), 100, TimeSpan.FromDays(8));

        var result = await Service(box).ScanSystemAsync(token: TestContext.Current.CancellationToken);
        var paths = CandidatePaths(result);

        Assert.Contains(oldLog, paths);
        Assert.Contains(dump, paths);
        Assert.Contains(lkr, paths);
        Assert.Contains(memory, paths);
        Assert.Contains(wer, paths);
        Assert.DoesNotContain(newLog, paths);
        Assert.DoesNotContain(notDump, paths);
        Assert.DoesNotContain(lkrOther, paths);
        Assert.DoesNotContain(userTemp, paths);
        Assert.All(result.Sections, s => Assert.Equal(CleanScope.System, s.Scope));
        Assert.True(result.Sections.Single(s => s.Id == "system-memory-dump").IsOptional);
    }

    // ---------------------------------------------------------------- dry run

    [Fact]
    public async Task Scan_DeletesNothing()
    {
        using var box = new CleanerSandbox();
        BuildChrome(box);
        box.File(box.Temp("old.tmp"), 100);
        box.File(box.Temp(@"olddir\a.bin"), 100);
        CleanerSandbox.AgeTree(box.Temp("olddir"), CleanerSandbox.Old);
        box.File(box.Local(@"CrashDumps\app.exe.1.dmp"), 100);
        box.File(box.Local(@"D3DSCache\x\y"), 100);
        CleanerSandbox.AgeTree(box.Local("D3DSCache"), CleanerSandbox.Old);
        box.File(box.Roaming(@"Slack\Code Cache\js\i"), 100);
        box.File(box.Local(@"npm-cache\_cacache\content-v2\x"), 100);
        box.File(Path.Combine(box.Paths.Downloads!, "x.crdownload"), 100);
        box.File(Path.Combine(box.Paths.WinDir, @"Temp\old.log"), 100);
        box.File(Path.Combine(box.Paths.WinDir, "MEMORY.DMP"), 100);
        box.Junction(box.Temp("link"), box.Local("CrashDumps"));

        var before = box.Snapshot();
        var user = await ScanAsync(box);
        var system = await Service(box).ScanSystemAsync(token: TestContext.Current.CancellationToken);
        var after = box.Snapshot();

        Assert.True(user.TotalItems >= 8, $"found {user.TotalItems}");
        Assert.True(system.TotalItems >= 2, $"found {system.TotalItems}");
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Scan_CanBeCancelled()
    {
        using var box = new CleanerSandbox();
        box.File(box.Temp("old.tmp"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(box).ScanAsync(token: cts.Token));
    }
}
