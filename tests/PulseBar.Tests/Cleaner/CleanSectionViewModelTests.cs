using PulseBar.Models;
using PulseBar.ViewModels;
using Xunit;

namespace PulseBar.Tests.Cleaner;

public class CleanSectionViewModelTests
{
    private static CleanSection Section(int items, bool optional = false)
    {
        var section = new CleanSection { Id = "s", Title = "S", IsOptional = optional };
        for (int i = 1; i <= items; i++)
        {
            section.Candidates.Add(new CleanCandidate { Path = $@"C:\x\item{i}", RootPath = @"C:\x", Bytes = (ulong)i * 1024 });
        }

        return section;
    }

    [Fact]
    public void RegularSection_StartsChecked_AndListsTheTenBiggest()
    {
        int changes = 0;
        var vm = new CleanSectionViewModel(Section(13), () => changes++);

        Assert.True(vm.IsSelected);
        Assert.Equal(CleanSectionViewModel.TopItemCount, vm.TopItems.Count);
        Assert.Equal("item13", vm.TopItems[0].Name);
        Assert.Equal(@"C:\x\item13", vm.TopItems[0].Path);
        Assert.Equal("… and 3 more", vm.MoreText);

        vm.IsSelected = false;
        Assert.Equal(1, changes);
    }

    [Fact]
    public void OptionalSection_StartsUnchecked()
    {
        var vm = new CleanSectionViewModel(Section(2, optional: true), () => { });

        Assert.False(vm.IsSelected);
        Assert.Equal("", vm.MoreText);
    }

    [Fact]
    public void EmptySection_CantBeChecked()
    {
        var vm = new CleanSectionViewModel(Section(0), () => { });

        Assert.False(vm.HasItems);
        Assert.False(vm.IsSelected);
        vm.IsSelected = true;
        Assert.False(vm.IsSelected);
    }

    [Fact]
    public void SkipText_ListsReasonsByCount()
    {
        var section = Section(1);
        section.AddSkip(@"C:\x\a", SkipReason.InUse);
        section.AddSkip(@"C:\x\b", SkipReason.TooRecent);
        section.AddSkip(@"C:\x\c", SkipReason.TooRecent);

        var vm = new CleanSectionViewModel(section, () => { });

        Assert.Equal("Skipped: 2 too recent, 1 in use", vm.SkippedText);
    }
}
