using System.Windows;

namespace Windocean;

public partial class ReportPrivacyDialog : Window
{
    internal ReportPrivacyDialog(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        Resources.MergedDictionaries.Add(owner.Resources);
    }

    internal bool IncludePaths => IncludePathsOption.IsChecked == true;

    private void Accept(object sender, RoutedEventArgs e) => DialogResult = true;
}
