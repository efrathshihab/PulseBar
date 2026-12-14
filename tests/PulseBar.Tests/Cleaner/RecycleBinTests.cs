using System.IO;
using PulseBar.Models;
using PulseBar.Services.Cleaner;
using Xunit;

namespace PulseBar.Tests.Cleaner;

/// <summary>The Recycle Bin section, with a fake bin: tests never query or empty the real one.</summary>
public class RecycleBinTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class FakeRecycleBin : IRecycleBin
    {
        public RecycleBinInfo? Info { get; set; }

        public string? EmptyError { get; set; }

        public int EmptyCalls { get; private set; }

        public RecycleBinInfo? Query() => Info;

        public string? Empty()
        {
            EmptyCalls++;
            if (EmptyError is null)
            {
                Info = new RecycleBinInfo(0, 0);
            }

            return EmptyError;
        }
    }

    private static CleanerService Service(CleanerSandbox box, IRecycleBin? bin) =>
        new(box.Paths, () => new HashSet<string>(), log: _ => { }, runningPackagesSnapshot: () => new HashSet<string>(), recycleBin: bin);

    private static string LogText(CleanRunResult result) => File.ReadAllText(result.LogPath!);

    [Fact]
    public async Task Scan_ShowsTheBin_AsAnOptionalUncheckedSection()
    {
        using var box = new CleanerSandbox();
        var bin = new FakeRecycleBin { Info = new RecycleBinInfo(5_000, 12) };

        var scan = await Service(box, bin).ScanAsync(token: Token);
        var section = scan.Sections.Single(s => s.Id == CleanerService.RecycleBinSectionId);

        Assert.True(section.IsOptional);
        Assert.False(section.SelectedByDefault);
        Assert.Equal(5_000UL, section.TotalBytes);
        Assert.Equal(12, section.ItemCount);
        Assert.Empty(section.Candidates);
        Assert.Equal(0, bin.EmptyCalls);
    }

    [Fact]
    public async Task WithoutABin_ThereIsNoSection()
    {
        using var box = new CleanerSandbox();

        var scan = await Service(box, null).ScanAsync(token: Token);

        Assert.DoesNotContain(scan.Sections, s => s.Id == CleanerService.RecycleBinSectionId);
    }

    [Fact]
    public async Task UnknownSize_IsNA_AndCantBeChosen()
    {
        using var box = new CleanerSandbox();
        var bin = new FakeRecycleBin { Info = null };

        var scan = await Service(box, bin).ScanAsync(token: Token);
        var section = scan.Sections.Single(s => s.Id == CleanerService.RecycleBinSectionId);

        Assert.Equal(0, section.ItemCount);
        Assert.Contains(section.Notes, n => n.StartsWith("N/A"));
    }

    [Fact]
    public async Task Selected_EmptiesOnce_AndLogsOneLineWithTheSize()
    {
        using var box = new CleanerSandbox();
        var bin = new FakeRecycleBin { Info = new RecycleBinInfo(5_000, 12) };
        var service = Service(box, bin);

        var result = await service.CleanAsync(await service.ScanAsync(token: Token), [CleanerService.RecycleBinSectionId], token: Token);

        Assert.Equal(1, bin.EmptyCalls);
        Assert.Equal(5_000UL, result.FreedBytes);
        Assert.Equal(12, result.CleanedItems);
        Assert.Single(File.ReadLines(result.LogPath!), l => l.Contains("\tEMPTIED\t5000\tRecycle Bin (12 items)"));
    }

    [Fact]
    public async Task NotSelected_IsNeverEmptied()
    {
        using var box = new CleanerSandbox();
        box.File(box.Temp("old.tmp"), 100);
        var bin = new FakeRecycleBin { Info = new RecycleBinInfo(5_000, 12) };
        var service = Service(box, bin);

        await service.CleanAsync(await service.ScanAsync(token: Token), ["temp"], token: Token);

        Assert.Equal(0, bin.EmptyCalls);
    }

    [Theory]
    [InlineData(13, 5_000UL)]
    [InlineData(12, 5_001UL)]
    public async Task GrownSinceTheScan_IsKept(long itemsNow, ulong bytesNow)
    {
        using var box = new CleanerSandbox();
        var bin = new FakeRecycleBin { Info = new RecycleBinInfo(5_000, 12) };
        var service = Service(box, bin);
        var scan = await service.ScanAsync(token: Token);

        // The user deletes something else after the scan: they haven't seen it, so nothing is emptied
        bin.Info = new RecycleBinInfo(bytesNow, itemsNow);
        var result = await service.CleanAsync(scan, [CleanerService.RecycleBinSectionId], token: Token);

        Assert.Equal(0, bin.EmptyCalls);
        Assert.Equal(0UL, result.FreedBytes);
        Assert.Equal(1, result.SkipCount(SkipReason.TooRecent));
        Assert.Contains("SKIPPED\tTooRecent\tRecycle Bin", LogText(result));
    }

    [Fact]
    public async Task ShrunkSinceTheScan_IsEmptied_WithTheCurrentSize()
    {
        using var box = new CleanerSandbox();
        var bin = new FakeRecycleBin { Info = new RecycleBinInfo(5_000, 12) };
        var service = Service(box, bin);
        var scan = await service.ScanAsync(token: Token);

        bin.Info = new RecycleBinInfo(1_000, 3);
        var result = await service.CleanAsync(scan, [CleanerService.RecycleBinSectionId], token: Token);

        Assert.Equal(1, bin.EmptyCalls);
        Assert.Equal(1_000UL, result.FreedBytes);
    }

    [Fact]
    public async Task EmptyFailure_IsASkip_NotACrash()
    {
        using var box = new CleanerSandbox();
        var bin = new FakeRecycleBin { Info = new RecycleBinInfo(5_000, 12), EmptyError = "SHEmptyRecycleBin failed (0x80004005)" };
        var service = Service(box, bin);

        var result = await service.CleanAsync(await service.ScanAsync(token: Token), [CleanerService.RecycleBinSectionId], token: Token);

        Assert.Equal(0UL, result.FreedBytes);
        Assert.Equal(1, result.SkipCount(SkipReason.Inaccessible));
        Assert.Contains("0x80004005", LogText(result));
    }

    [Fact]
    public async Task CancelledClean_LeavesTheBin()
    {
        using var box = new CleanerSandbox();
        var bin = new FakeRecycleBin { Info = new RecycleBinInfo(5_000, 12) };
        var service = Service(box, bin);
        var scan = await service.ScanAsync(token: Token);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await service.CleanAsync(scan, [CleanerService.RecycleBinSectionId], token: cts.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(0, bin.EmptyCalls);
    }
}
