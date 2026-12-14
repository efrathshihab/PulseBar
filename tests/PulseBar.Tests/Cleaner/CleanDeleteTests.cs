using System.IO;
using System.Text.RegularExpressions;
using PulseBar.Models;
using PulseBar.Services.Cleaner;
using Xunit;

namespace PulseBar.Tests.Cleaner;

/// <summary>Real deletes, only ever inside a sandbox folder in %TEMP%.</summary>
public class CleanDeleteTests
{
    private static readonly IReadOnlySet<string> NothingRunning = new HashSet<string>();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A service whose "running" set and clock the test can change between scan and clean.</summary>
    private sealed class Harness
    {
        public Harness(CleanerSandbox box)
        {
            Box = box;
            Service = new CleanerService(box.Paths, () => Running, () => Now, log: _ => { }, runningPackagesSnapshot: () => Packages);
        }

        public CleanerSandbox Box { get; }

        public CleanerService Service { get; }

        public HashSet<string> Running { get; set; } = [];

        public HashSet<string> Packages { get; set; } = [];

        public DateTime Now { get; set; } = DateTime.UtcNow;

        public Task<CleanScanResult> ScanAsync() => Service.ScanAsync(token: Token);

        public async Task<CleanRunResult> CleanAsync(CleanScanResult scan, params string[] sections) =>
            await Service.CleanAsync(scan, sections.Length > 0 ? sections : scan.Sections.Select(s => s.Id).ToArray(), token: Token);
    }

    [Fact]
    public async Task Clean_DeletesCandidates_AndKeepsTheRoot()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string file = box.File(box.Temp("old.tmp"), 100);
        string dir = box.Temp("olddir");
        box.File(Path.Combine(dir, @"a\b\c.bin"), 50);
        box.File(Path.Combine(dir, "d.bin"), 25);
        CleanerSandbox.AgeTree(dir, CleanerSandbox.Old);
        string fresh = box.File(box.Temp("fresh.tmp"), 10, CleanerSandbox.Fresh);

        var scan = await h.ScanAsync();
        var result = await h.CleanAsync(scan, "temp");

        Assert.False(File.Exists(file));
        Assert.False(Directory.Exists(dir));
        Assert.True(File.Exists(fresh));
        Assert.True(Directory.Exists(box.Paths.Temp));
        Assert.Equal(175UL, result.FreedBytes);
        Assert.Equal(3, result.DeletedFiles);
        Assert.Equal(2, result.CleanedItems);
        Assert.False(result.Cancelled);
        Assert.NotNull(result.FreeBytesBefore);
        Assert.NotNull(result.FreeBytesAfter);
    }

    [Fact]
    public async Task JunctionInsideCandidate_IsSkipped_AndTargetSurvives()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string outside = box.At("outside_secret");
        string secret = box.File(Path.Combine(outside, "keep.txt"), 4096);
        string secretDeep = box.File(Path.Combine(outside, @"sub\deep.txt"), 10);

        string tree = box.Temp("tree");
        string own = box.File(Path.Combine(tree, "own.bin"), 8);
        string link = box.Junction(Path.Combine(tree, @"nested\link"), outside);
        string rootLink = box.Junction(box.Temp("rootlink"), outside);
        CleanerSandbox.AgeTree(tree, CleanerSandbox.Old);

        var scan = await h.ScanAsync();
        var result = await h.CleanAsync(scan, "temp");

        Assert.True(File.Exists(secret));
        Assert.True(File.Exists(secretDeep));
        Assert.True(Directory.Exists(link)); // The link itself is left as is
        Assert.True(Directory.Exists(rootLink));
        Assert.False(File.Exists(own));
        Assert.Equal(8UL, result.FreedBytes);
        Assert.True(result.SkipCount(SkipReason.Link) >= 1);
        Assert.Equal(1, result.PartlyCleanedItems);
    }

    [Fact]
    public async Task CandidateSwappedForJunctionAfterScan_IsNotFollowed()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string outside = box.At("outside_secret");
        string secret = box.File(Path.Combine(outside, "keep.txt"), 4096);

        string victim = box.Temp("victim");
        box.File(Path.Combine(victim, "x.bin"), 10);
        CleanerSandbox.AgeTree(victim, CleanerSandbox.Old);

        var scan = await h.ScanAsync();
        Assert.Contains(scan.Sections.Single(s => s.Id == "temp").Candidates, c => c.Path == victim);

        // TOCTOU: between scan and clean the folder becomes a junction to somewhere else
        Directory.Delete(victim, recursive: true);
        box.Junction(victim, outside);

        var result = await h.CleanAsync(scan, "temp");

        Assert.True(File.Exists(secret));
        Assert.Equal(0UL, result.FreedBytes);
        Assert.Equal(1, result.SkipCount(SkipReason.Link));
    }

    [Fact]
    public async Task ParentSwappedForJunctionAfterScan_IsNotFollowed()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string outside = box.At("outside_profile");
        string secret = box.File(Path.Combine(outside, @"Cache\Cache_Data\f_1"), 100);

        string profile = box.Local(@"Google\Chrome\User Data\Default");
        box.File(Path.Combine(profile, @"Cache\Cache_Data\f_1"), 100);

        var scan = await h.ScanAsync();

        // The profile folder above the candidate becomes a junction
        Directory.Delete(profile, recursive: true);
        box.Junction(profile, outside);

        var result = await h.CleanAsync(scan, "browsers");

        Assert.True(File.Exists(secret));
        Assert.Equal(1, result.SkipCount(SkipReason.Link));
    }

    [Fact]
    public async Task LockedFile_IsSkipped_AndTheRestIsDeleted()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string dir = box.Temp("olddir");
        string a = box.File(Path.Combine(dir, "a.bin"), 10);
        string b = box.File(Path.Combine(dir, @"sub\b.bin"), 10);
        string locked = box.File(Path.Combine(dir, "locked.bin"), 10);
        CleanerSandbox.AgeTree(dir, CleanerSandbox.Old);
        string other = box.File(box.Temp("other.tmp"), 10);

        var scan = await h.ScanAsync();
        CleanRunResult result;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await h.CleanAsync(scan, "temp");
        }

        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(a));
        Assert.False(File.Exists(b));
        Assert.False(File.Exists(other));
        Assert.Equal(1, result.SkipCount(SkipReason.InUse));
        Assert.Equal(1, result.PartlyCleanedItems);
        Assert.Equal(1, result.CleanedItems);
    }

    [Fact]
    public async Task ReadOnlyFile_IsDeleted()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string file = box.File(box.Temp("ro.tmp"), 10);
        File.SetAttributes(file, FileAttributes.ReadOnly);

        var result = await h.CleanAsync(await h.ScanAsync(), "temp");

        Assert.False(File.Exists(file));
        Assert.Equal(1, result.DeletedFiles);
    }

    [Fact]
    public async Task ProtectedEntryInsideCandidate_IsKept()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string dir = box.Temp("olddir");
        string key = box.File(Path.Combine(dir, @".ssh\id_ed25519"), 10);
        string vhd = box.File(Path.Combine(dir, "disk.vhdx"), 10);
        string junk = box.File(Path.Combine(dir, "junk.bin"), 10);
        CleanerSandbox.AgeTree(dir, CleanerSandbox.Old);

        var result = await h.CleanAsync(await h.ScanAsync(), "temp");

        Assert.True(File.Exists(key));
        Assert.True(File.Exists(vhd));
        Assert.False(File.Exists(junk));
        Assert.Equal(2, result.SkipCount(SkipReason.Protected));
    }

    [Fact]
    public async Task ItemChangedAfterScan_IsSkippedAsTooRecent()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string dir = box.Temp("olddir");
        string a = box.File(Path.Combine(dir, "a.bin"), 10);
        CleanerSandbox.AgeTree(dir, CleanerSandbox.Old);

        var scan = await h.ScanAsync();
        string added = box.File(Path.Combine(dir, "new.bin"), 10, TimeSpan.Zero);
        var result = await h.CleanAsync(scan, "temp");

        Assert.True(File.Exists(a));
        Assert.True(File.Exists(added));
        Assert.Equal(1, result.SkipCount(SkipReason.TooRecent));
    }

    [Fact]
    public async Task AppStartedAfterScan_IsSkipped()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string chrome = box.File(box.Local(@"Google\Chrome\User Data\Default\Cache\Cache_Data\f_1"), 100);
        string slack = box.File(box.Roaming(@"Slack\Code Cache\js\i"), 100);
        string pkg = box.File(box.Local(@"Packages\Contoso.App_abc\TempState\t.tmp"), 100);
        string edgeLock = box.Local(@"Microsoft\Edge\User Data");
        string edge = box.File(Path.Combine(edgeLock, @"Default\GPUCache\data_0"), 100);

        var scan = await h.ScanAsync();
        h.Running = ["chrome", "slack"];
        h.Packages = ["Contoso.App_abc"];
        box.File(Path.Combine(edgeLock, "lockfile"), 0);

        var result = await h.CleanAsync(scan, "browsers", "apps", "store");

        Assert.True(File.Exists(chrome));
        Assert.True(File.Exists(slack));
        Assert.True(File.Exists(pkg));
        Assert.True(File.Exists(edge));
        Assert.Equal(0, result.DeletedFiles);
        Assert.Equal(4, result.SkipCount(SkipReason.AppRunning));
    }

    [Fact]
    public async Task ObsoleteExtensionReferencedAfterScan_IsKept()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string root = Path.Combine(box.Profile, @".vscode\extensions");
        CollectorTests.BuildExtensions(box, @".vscode\extensions", ["pub.ext-1.0.0", "pub.ext-1.2.0"],
            """{"pub.ext-1.0.0":true}""", CollectorTests.Manifest(root, "pub.ext-1.2.0"));

        var scan = await h.ScanAsync();
        Assert.Contains(scan.Sections.Single(s => s.Id == "dev").Candidates, c => c.Path.EndsWith("pub.ext-1.0.0"));

        // The editor starts using the old folder again
        File.WriteAllText(Path.Combine(root, "extensions.json"), CollectorTests.Manifest(root, "pub.ext-1.0.0", "pub.ext-1.2.0"));
        var result = await h.CleanAsync(scan, "dev");

        Assert.True(File.Exists(Path.Combine(root, @"pub.ext-1.0.0\package.json")));
        Assert.Equal(1, result.SkipCount(SkipReason.NotAllowlisted));
    }

    [Fact]
    public async Task OnlySelectedSections_AreCleaned()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string dump = box.File(box.Local(@"CrashDumps\app.exe.1.dmp"), 100);
        string temp = box.File(box.Temp("old.tmp"), 100);

        var result = await h.CleanAsync(await h.ScanAsync(), "crash");

        Assert.False(File.Exists(dump));
        Assert.True(File.Exists(temp));
        Assert.Equal(1, result.DeletedFiles);
    }

    [Fact]
    public async Task OnlyTheLatestUnusedFreshScan_CanBeCleaned()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string temp = box.File(box.Temp("old.tmp"), 100);

        var first = await h.ScanAsync();
        var second = await h.ScanAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.CleanAsync(first, "temp"));
        Assert.True(File.Exists(temp));

        // Too old
        h.Now += CleanerService.MaxScanAge + TimeSpan.FromMinutes(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.CleanAsync(second, "temp"));
        Assert.True(File.Exists(temp));

        // Fresh scan works once, then is used up
        var third = await h.ScanAsync();
        await h.CleanAsync(third, "temp");
        Assert.False(File.Exists(temp));
        Assert.Null(h.Service.LatestScan);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.CleanAsync(third, "temp"));
    }

    [Fact]
    public async Task CancelledClean_DeletesNothingMore()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string a = box.File(box.Temp("a.tmp"), 100);
        string b = box.File(box.Temp("b.tmp"), 100);

        var scan = await h.ScanAsync();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var result = await h.Service.CleanAsync(scan, ["temp"], token: cts.Token);

        Assert.True(result.Cancelled);
        Assert.True(File.Exists(a));
        Assert.True(File.Exists(b));
    }

    [Fact]
    public async Task SystemSections_AreNeverCleanedByTheUserApp()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string log = box.File(Path.Combine(box.Paths.WinDir, @"Temp\old.log"), 100);

        var scan = await h.ScanAsync();
        var result = await h.CleanAsync(scan, "system-temp");

        Assert.True(File.Exists(log));
        Assert.Equal(0, result.DeletedFiles);
    }

    [Fact]
    public async Task AuditLog_ListsEveryDeleteAndSkip()
    {
        using var box = new CleanerSandbox();
        var h = new Harness(box);
        string deleted = box.File(box.Temp("old.tmp"), 123);
        string dir = box.Temp("olddir");
        box.File(Path.Combine(dir, "x.bin"), 7);
        string locked = box.File(Path.Combine(dir, "locked.bin"), 7);
        CleanerSandbox.AgeTree(dir, CleanerSandbox.Old);

        var scan = await h.ScanAsync();
        CleanRunResult result;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = await h.CleanAsync(scan, "temp");
        }

        string logDir = Path.Combine(box.Paths.PulseBarData, "logs");
        Assert.NotNull(result.LogPath);
        Assert.Equal(logDir, Path.GetDirectoryName(result.LogPath));
        Assert.Matches(new Regex(@"^clean-\d{8}-\d{6}\.log$"), Path.GetFileName(result.LogPath));

        string text = File.ReadAllText(result.LogPath!);
        Assert.Contains($"DELETED\t123\t{deleted}", text);
        Assert.Contains($"DELETED\t7\t{Path.Combine(dir, "x.bin")}", text);
        Assert.Contains($"SKIPPED\tInUse\t{locked}", text);
        Assert.Contains("Finished: freed 130 bytes", text);
    }
}
