using System.Windows;

namespace Windocean;

public partial class Dashboard
{
    private void LoadUpdateSettings() =>
        InstalledUpdateVersion.Text = $"Version {ReleaseUpdates.InstalledVersion.ToString(3)}";

    private void OpenMicrosoftStore(object sender, RoutedEventArgs e)
    {
        var opened = ReleaseUpdates.OpenMicrosoftStore();
        StoreLaunchStatus.Text = opened ? "" : "Couldn't open the listing. Search for WindOcean Clean in Microsoft Store.";
        StoreLaunchStatus.Visibility = opened ? Visibility.Collapsed : Visibility.Visible;
    }
}
