using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;

namespace Windocean;

public partial class Dashboard
{
    private readonly Func<CancellationToken, Task<Version?>> findLatestRelease;
    private CancellationTokenSource? updateCheck;
    private Version? availableRelease;

    private async Task LoadUpdateSettingsAsync()
    {
        InstalledUpdateVersion.Text = $"Installed version {ReleaseUpdates.InstalledVersion}";
        try
        {
            var enabled = await Task.Run(store.CheckForUpdatesOnStartup);
            if (closing) return;
            StartupUpdateCheck.IsChecked = enabled;
            StartupUpdateCheck.IsEnabled = true;
            CheckForUpdatesButton.IsEnabled = true;
            if (enabled) await CheckForUpdatesAsync();
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            if (closing) return;
            CheckForUpdatesButton.IsEnabled = true;
            UpdateCheckStatus.Text = "Could not read the startup update preference.";
        }
    }

    private async void StartupUpdateCheckChanged(object sender, RoutedEventArgs e)
    {
        var enabled = StartupUpdateCheck.IsChecked == true;
        StartupUpdateCheck.IsEnabled = false;
        try { await Task.Run(() => store.SetCheckForUpdatesOnStartup(enabled)); }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            StartupUpdateCheck.IsChecked = !enabled;
            UpdateCheckStatus.Text = "Could not save the startup update preference.";
        }
        finally { StartupUpdateCheck.IsEnabled = !closing; }
    }

    private async void CheckForUpdates(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync();

    private async Task CheckForUpdatesAsync()
    {
        if (closing || updateCheck is not null) return;
        using var source = new CancellationTokenSource();
        updateCheck = source;
        CheckForUpdatesButton.IsEnabled = false;
        UpdateCheckStatus.Text = "Checking GitHub for updates…";
        try
        {
            var latest = await findLatestRelease(source.Token);
            if (closing) return;
            var newer = latest is not null && latest > ReleaseUpdates.InstalledVersion;
            availableRelease = newer ? latest : null;
            UpdateCheckStatus.Text = newer ? $"Version {latest} is available."
                : latest is null ? "No published Windows release was found."
                : "You’re running the latest version.";
            UpdateNotice.Visibility = newer ? Visibility.Visible : Visibility.Collapsed;
            if (newer)
            {
                UpdateNoticeMessage.Text = $"Windocean Clean {latest} is available. Please update when convenient.";
                UIElementAutomationPeer.FromElement(UpdateNoticeMessage)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            if (!closing) UpdateCheckStatus.Text = "Could not check for updates. Try again later.";
        }
        finally
        {
            updateCheck = null;
            CheckForUpdatesButton.IsEnabled = !closing;
        }
    }

    private void DismissUpdate(object sender, RoutedEventArgs e) => UpdateNotice.Visibility = Visibility.Collapsed;

    private void OpenUpdateRelease(object sender, RoutedEventArgs e)
    {
        if (availableRelease is not { } release) return;
        try { Process.Start(new ProcessStartInfo(ReleaseUpdates.ReleasePage(release).AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Status.Text = "Could not open the browser. Look for the update on Windocean Clean’s GitHub Releases page.";
        }
    }
}
