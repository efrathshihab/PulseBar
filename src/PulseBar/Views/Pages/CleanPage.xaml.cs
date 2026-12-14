using System.Windows;
using System.Windows.Controls;
using PulseBar.Utilities;
using PulseBar.ViewModels;
using Wpf.Ui.Controls;

namespace PulseBar.Views.Pages;

public partial class CleanPage : UserControl
{
    public CleanPage()
    {
        InitializeComponent();

        // The header's free space is read when the tab is shown, not every second
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true && DataContext is CleanViewModel vm && !vm.IsBusy)
            {
                vm.RefreshFreeSpace();
            }
        };
    }

    /// <summary>System files: Clean, Preview only (still needs admin to read them) or Cancel (default).</summary>
    private async void CleanSystem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is not CleanViewModel { CanCleanSystem: true } vm ||
                Window.GetWindow(this) is not { } window ||
                ContentDialogHost.GetForWindow(window) is not { } host)
            {
                return;
            }

            var dialog = new ContentDialog(host)
            {
                Title = "Clean system files?",
                Content = "Windows will ask for administrator access. Then files older than 7 days are deleted from " +
                          "Windows Temp, system error reports and crash dumps (Minidump, LiveKernelReports). " +
                          "MEMORY.DMP and user folders are never touched. This can't be undone. " +
                          "Preview only lists what would be deleted.",
                PrimaryButtonText = "Clean",
                SecondaryButtonText = "Preview only",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                DialogMaxWidth = 320,
            };

            var choice = await dialog.ShowAsync();
            if (choice is ContentDialogResult.Primary or ContentDialogResult.Secondary)
            {
                await vm.RunSystemCleanAsync(dryRun: choice == ContentDialogResult.Secondary);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Cleaner: system clean click failed", ex);
        }
    }

    /// <summary>Asks before deleting; the default button is Cancel.</summary>
    private async void CleanSelected_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is not CleanViewModel { CanClean: true } vm ||
                Window.GetWindow(this) is not { } window ||
                ContentDialogHost.GetForWindow(window) is not { } host)
            {
                return;
            }

            var dialog = new ContentDialog(host)
            {
                Title = "Clean selected?",
                Content = $"{vm.SelectedBytesText} in {CleanSectionViewModel.Plural(vm.SelectedItems, "item")} will be deleted. " +
                          "This can't be undone: files don't go to the Recycle Bin. " +
                          "Anything in use, changed since the scan or in doubt is skipped.",
                PrimaryButtonText = "Clean",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                DialogMaxWidth = 320,
            };

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                await vm.CleanSelectedAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Cleaner: clean click failed", ex);
        }
    }
}
