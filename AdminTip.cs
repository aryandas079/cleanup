using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CrispHaze;

// A short, dismissible tip: running as administrator unlocks the protected folders.
public sealed partial class MainWindow
{
    private async Task ShowAdminTipOnStartAsync()
    {
        // The UI tests set this so the tip does not cover the window they drive.
        if (AppEnvironment.IsElevated || AppSettingsStore.Current.HideAdminTip ||
            Environment.GetEnvironmentVariable("CRISPHAZE_NO_TIPS") == "1") return;
        try { await Task.Delay(1200, _lifetime.Token); }
        catch (OperationCanceledException) { return; }
        await ShowAdminTipAsync();
    }

    private async Task ShowAdminTipAsync()
    {
        var body = new StackPanel { Spacing = 10, MaxWidth = 440 };
        body.Children.Add(Para("CrispHaze is running with normal permissions. As administrator it can also scan and clean protected folders and read more hardware details."));

        // Only a portable copy can restart itself; a Store app has to be started that way from Windows.
        if (!AppEnvironment.CanRestartElevated)
        {
            var steps = new StackPanel { Spacing = 6 };
            string[] lines =
            [
                "1.  Close CrispHaze.",
                "2.  Open Start and find CrispHaze.",
                "3.  Right-click it and choose Run as administrator. On Windows 10 it is under More.",
                "4.  Choose Yes when Windows asks."
            ];
            foreach (var line in lines) steps.Children.Add(Para(line));
            body.Children.Add(steps);
        }

        body.Children.Add(Para("This is optional. Everything in your own account works without it.", true, 13));
        var never = new CheckBox { Content = "Don't show again", IsChecked = AppSettingsStore.Current.HideAdminTip };
        body.Children.Add(never);

        var dialog = new ContentDialog
        {
            Title = "Unlock full cleanup",
            Content = new ScrollViewer { Content = body },
            CloseButtonText = "Got it",
            PrimaryButtonText = AppEnvironment.CanRestartElevated ? "Restart as administrator" : "",
            DefaultButton = ContentDialogButton.Close
        };
        bool shown = !_sheetOpen;
        var result = await ShowSheet(dialog);
        if (!shown) return; // another dialog was open, so the choice was not offered

        bool hide = never.IsChecked == true;
        if (hide != AppSettingsStore.Current.HideAdminTip)
        {
            AppSettingsStore.Current.HideAdminTip = hide;
            AppSettingsStore.Save();
        }
        if (result == ContentDialogResult.Primary) AppEnvironment.RestartElevated();
    }

    private async void AdminTip_Click(object sender, RoutedEventArgs e) => await ShowAdminTipAsync();
}
